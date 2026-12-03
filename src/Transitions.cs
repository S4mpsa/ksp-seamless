using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using KSP.UI;
using UnityEngine;

namespace Seamless
{
    /// <summary>
    /// Loading screens as camera moves. A Harmony prefix on HighLogic.LoadScene holds back two
    /// scene loads from the flight scene:
    ///
    ///   Space Center: the camera pulls out to the Kerbin shot; that frame is captured and frozen
    ///     on a persistent overlay (bars, "Kerbin / Kerbal Space Center / date"), the load runs
    ///     underneath, and once the Space Center is ready the frozen frame dissolves into it.
    ///   Switching to an unloaded vessel (a full flight-scene reload): the camera pulls out to the
    ///     establishing shot of the target (same planet: the target's own shot; elsewhere: the
    ///     current planet), frozen while loading with the target's name and situation; in the new
    ///     scene the camera starts on that same shot live, dissolves in, and zooms straight into
    ///     the normal flight camera view of the craft (the craft held on screen all the way).
    ///
    /// The 3D world cannot keep rendering through a load (KSP unloads the old scene first), so the
    /// frozen frame is the loading screen. Everything fails safe: an exception or a missing piece
    /// runs the normal load at once.
    /// </summary>
    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public sealed class Transitions : MonoBehaviour
    {
        private const string LockId = "SeamlessTransition";
        private static readonly FieldInfo MaskInstanceField =
            typeof(LoadingBufferMask).GetField("Instance", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        private static Transitions instance;

        /// <summary>A transition has hidden the HUD and is still running: KSP's ShowUI is held back
        /// (Cleanup shows it once the transition is over).</summary>
        internal static bool HoldingHud => instance != null && instance.phase != Phase.Idle && instance.uiHidden;
        /// <summary>A transition is running (for other mods' screens drawn over the game).</summary>
        internal static bool Busy => instance != null && instance.phase != Phase.Idle;
        private static bool bypass;

        private enum Phase { Idle, Depart, Capture, PendingLoad, Loading, Arrive, ArriveKsc, Reveal }
        // SpaceCenter: flight -> Space Center / Tracking Station (reveal); VesselSwitch: to a craft
        // (arrive); Editor: Space Center -> VAB / SPH (reveal); KscToTracking: Space Center ->
        // Tracking Station (reveal); Launch: VAB / SPH -> launch site (arrive from the door);
        // ToKsc: Tracking Station -> Space Center and SaveLoad: main menu -> a save's Space Center
        // (both arrive from a Kerbin shot, zooming down into the Space Center view)
        private enum Kind { SpaceCenter, VesselSwitch, Editor, KscToTracking, Launch, ToKsc, SaveLoad, EditorExit, FlightToEditor, EditorToTracking, TrackingToEditor, EditorSwitch, RevertToLaunch, ToMainMenu }

        private Settings S;
        private Phase phase = Phase.Idle;
        private Kind kind;
        private GameScenes targetScene;
        private double t;
        private bool loadIssued, sceneArrived, uiHidden;
        // the target scene has been loaded by Unity since our load; awaitReload: it was requested
        // again after that (another mod reloading it), so its first load no longer counts
        private bool targetLoaded, awaitReload;
        private int settle;

        private Vessel switchTarget;
        private int switchFrame = -1;

        // orbit lines of the scene we fly into (hidden while the card is up, restored on cleanup)
        private OrbitLines sceneOrbits;

        // arrive (Space Center): from a Kerbin shot down into the Space Center camera's own view.
        // Everything is re-read every frame (game time runs: the planet turns under the shot).
        private CameraRig kscRig;
        private SpaceCenterCamera2 kscScc;
        private Transform kscCt;               // the Space Center camera's transform (hand-over pose)
        private double kscHomeTan, kscSx;
        private Vector3d kscOffB;              // the opening shot, in Kerbin's own frame
        private Quaternion kscRotB;
        private double kscTan;
        private static double kscLat = double.NaN, kscLon;

        // Live loading: the arrival / reveal starts as soon as the new scene can be shown, while KSP
        // still finishes loading behind it (its own loading screen would stay up for that part).
        private float clickAt, loadAt;         // Time.realtimeSinceStartup
        private bool measuring, stockEndPending;
        private int usableFrames, smooth;      // frames usable / consecutive frames under 0.1 s
        private int stallFrames;
        private float maxStall;
        private double liveAt = -1;            // arrive: t when the frozen frame starts to dissolve
        private bool waitUnpack, unpackLogged;
        private bool retakeRequested;
        private int retakes;

        // Dynamic timing (preloaded transitions only, setting dynamicTiming): the camera move is
        // lengthened to cover the recorded load time and the card left out when the load should be
        // over at once. Each such load is measured from the switch to the card's dissolve.
        private bool preloaded, cardSkipped, holdCut;

        // In-place vessel switch (setting inSceneSwitch): the target craft (in space) is loaded when
        // the camera flight comes to rest on its shot, and KSP switches to it as to a loaded craft -
        // no save, no scene reload, no card; the arrival zoom follows straight on.
        private bool inSceneSwitch;

        // Direct flight (in-place switches): one camera move from the departing craft to the
        // target craft's own camera view, homing on the craft itself (centred once the opening turn
        // is done) - no planet shot on the way. Far out the camera swings to above the craft's
        // horizon (directDirDist), so its planet never stands between. The craft is loaded and
        // switched to as the camera passes directSwitchDist (still far: the floating origin moves
        // to it unseen); the rest of the same move is flown as its arrival, on the same clock.
        private bool directFlight, directArrive;
        private CamPose directEnd;          // end pose relative to the target (planning; the flown end is rig.Home())
        private double directSwitchDist, directDirDist, directSwitchU = 1.0, directU0;
        private double lastU;

        // Switch probe: per rendered frame around an in-place switch (3 before, 12 after), what the
        // cameras and the craft's planet do - for the one-frame jumps seen at the switch.
        private int probeLeft, probeFrame;
        private bool probeStarted, probeHasPrev;
        private Quaternion probePrevRot;
        private static bool probeHooked;
        // Frame probe (hidden setting frameProbe): one line per rendered frame while the camera
        // moves (departure, arrival, Space Center arrival) - frame time, camera step, and where the
        // planet is drawn on screen, for jitter that a log of milestones cannot show.
        private int frameN;
        private string frameAnchor;
        private bool frameHasPrev;
        private Vector3 framePrevPx;
        private Vector3d framePrevCam;
        private Quaternion framePrevRot;

        // Scaled camera anchored to the arrival craft's planet as drawn: in the frame KSP moves the
        // floating origin to a newly active craft, the planets' scaled copies and their world
        // positions disagree by the shift (probe: the planet 18-26 degrees off, gone for a frame).
        // At the scaled camera's pre-cull (every position final) it is put at the planet's scaled
        // position plus the camera's offset from the planet, taken from the craft's orbit (or its
        // surface position when landed) - independent of the origin.
        private CelestialBody scaledFixBody;
        private Vector3d scaledFixRel;          // camera - planet centre, world axes, metres
        private bool scaledFixOn;
        private static bool scaledFixHooked, scaledFixBroken;
        private int scaledFixApartRun;
        private bool departApplied;         // the departure has put the camera somewhere (lastCam is valid)

        // The opening turn (from the current view to the path's own view) runs on its own clock,
        // departTurnSeconds, instead of along the path: on a long trip the path's first half takes
        // many seconds, and the camera seemed not to move.
        private double turnW = 1.0;
        private Quaternion turnFix = Quaternion.identity;
        private Vessel inSceneTarget;
        // The target craft is loaded preloadLeadSeconds before the switch (its load and its parts'
        // start then cost their own frames instead of one long one at the switch); its own ranges
        // while its unload range is lifted.
        private VesselRanges preloadRanges;
        private bool preloadTried;
        private const double preloadLeadSeconds = 0.4;
        private static bool stockSwitch;   // the next unloaded-target switch is KSP's own (fallback)
        private float cardEndAt;
        private string LoadKey => kind + " " + targetScene;

        // KSP's loading screen: drawn invisible while ours covers the scene (its own timing, which
        // also brings the UI back, keeps running), restored as soon as KSP itself hides it.
        private static Camera maskCam;
        private static int maskCull;
        private static CameraClearFlags maskClear;
        private static bool maskSuppressed;

        // depart
        private CameraRig rig;                 // arrival (flight scene)
        private ICamDriver drv;                // departure camera (flight, Space Center or Tracking Station)
        private Func<Vector3d> departAnchor;   // the departure's reference point (craft, or a fixed spot)
        private Func<bool> departAlive;
        private bool departFromFlight;
        private Behaviour reenableOnFail;      // the Space Center camera controller, paused while we fly
        private Vessel departVessel;
        private CelestialBody departBody;
        private CamPose departStart;
        private Func<Vector3d, CamPose> departTarget;   // final shot, relative to the departing anchor
        private CelestialBody travelBody;              // the flight closes in on this planet's centre
        private Func<Vector3d> travelSubject;          // and keeps this point locked on screen
        private Func<Vector3d> travelCenter;           // centre of the zoom when not the planet's (a building)
        private bool noRise;                           // short hops near the ground (into a building)
        private bool riseRequired;                     // the flight needs the turn (rise) to clear the planet
        private bool staticDepart;                     // no camera move before the load (editor)
        private EditorFacility launchFacility;
        private CamPose departMid;                     // end of the turn: behind the craft, facing the destination
        private double turnSeconds, travelSeconds;
        private double safeRadius;                     // departure planet radius + terrain margin
        private Vessel switchVessel;                   // the (unloaded) target during the flight
        private double switchVesselSize;

        // the card as it was in the captured frame (the capture includes it, so the live card
        // continues exactly from there)
        private OverlayFrame cardAtFreeze;
        private CelestialBody framedBody;      // planet in the frozen frame (leader-line layout), or null
        private Vector3d lastCam;
        private Quaternion lastRot;
        // every transition camera rotation goes through this: capped turning speed / acceleration
        private readonly TurnLimiter turn = new TurnLimiter();
        private const double TurnSettleMax = 1.0;   // transition seconds a move may run on for the camera to catch up

        /// <summary>Detail for checking a transition by its log; only with debugLog on.</summary>
        private void Diag(string m) { if (S != null && S.debugLog) Log.Info(m); }

        private Quaternion Turn(Quaternion target)
        {
            turn.MaxRate = S != null ? S.maxTurnRate * Math.PI / 180.0 : 0.0;
            turn.MaxAccel = S != null ? S.maxTurnAccel * Math.PI / 180.0 : 0.0;
            return turn.Step(target, Speed());
        }
        private double lastTanV;

        // frozen frame / text
        private Overlay overlay;
        private Overlay carriedOverlay;      // the card already up, for a load joined onto it (QuickStart)
        private bool qsHold, qsHoldGaveUp;
        private bool lowerThird;
        private float frozenZoom = 1f;
        private Vector2 frozenPlanet;
        private float frozenPlanetRadius;
        private bool frozenPlanetOnScreen;
        private string titleText, detailText;
        private Guid targetId;

        // arrive (vessel switch)
        private Vessel arriveVessel;
        private Func<Vector3d, CamPose> estPose;
        private double arriveSize;
        private double retStart = -1, retDur;
        private CamPose retFrom;
        private Paths.Plan arrivePlan, kscPlan;
        private double kscSettledAt = -1;
        private double kscWarmDoneAt = -1;     // the camera waited at the Space Center view (under the card) until then

        // the time of the last log line not from us: a scene still loading clouds, terrain and
        // textures logs as it goes (EVE, Parallax, Kopernicus, PQS); quiet = settled
        // (a mod logging every frame must not hold it forever: "quiet" = fewer than 6 lines in the window,
        // and a line seen more than RepeatLimit times since the arrival began is a repeating error or
        // status line, not loading, so it is not counted)
        private static readonly float[] foreignLogs = new float[6];
        private static int foreignLogNext;
        private static readonly Dictionary<string, int> logRepeats = new Dictionary<string, int>();
        private static int logRepeatsIgnored;
        private const int RepeatLimit = 3;

        private static void OnLog(string message, string stack, LogType type)
        {
            if (message != null && (message.StartsWith("[Seamless]", StringComparison.Ordinal)
                                    || message.StartsWith("[UIMasterController]", StringComparison.Ordinal))) return;
            if (Repeating(message)) { logRepeatsIgnored++; return; }
            foreignLogs[foreignLogNext] = Time.realtimeSinceStartup;
            foreignLogNext = (foreignLogNext + 1) % foreignLogs.Length;
        }

        /// <summary>The line (its first line, digits ignored) was already seen RepeatLimit times since
        /// <see cref="ResetLogRepeats"/>.</summary>
        private static bool Repeating(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            var sb = new System.Text.StringBuilder(Math.Min(message.Length, 160));
            for (int i = 0; i < message.Length && sb.Length < 160; i++)
            {
                char c = message[i];
                if (c == '\n' || c == '\r') break;
                if (!char.IsDigit(c)) sb.Append(c);
            }
            string key = sb.ToString();
            if (logRepeats.Count > 4000) logRepeats.Clear();
            logRepeats.TryGetValue(key, out int n);
            logRepeats[key] = n + 1;
            return n >= RepeatLimit;
        }

        private static void ResetLogRepeats()
        {
            logRepeats.Clear();
            logRepeatsIgnored = 0;
        }

        private bool Settled()
        {
            // the oldest of the last 6 lines is outside the window
            float oldest = foreignLogs[foreignLogNext];
            return MaskHidden() && smooth >= 10 && Time.realtimeSinceStartup - oldest >= S.settleQuietSeconds;
        }   // the zoom goes around the planet (anchor hidden behind it)
        private double skyWeight;

        // time is paused while the camera flies (the load then starts from the same moment)
        private bool pausedByUs;
        private float timeScaleBefore = 1f;
        private bool sceneHudHidden;           // HUD hidden again once the new scene showed it

        // the opening shot, carried across the load in the target planet's own (rotating) frame,
        // so the new scene starts on exactly the frozen frame instead of a re-solved shot
        private bool carryValid, carryAerial;
        private CelestialBody carryBody;
        private Vector3d carryOff;
        private Quaternion carryRot;
        private Vector3 carryRay;
        private double carryTanV;

        // ------------------------------------------------------------------ setup

        private void Awake()
        {
            if (instance != null) { Destroy(gameObject); return; }
            instance = this;
            DontDestroyOnLoad(gameObject);
            GameEvents.onVesselSwitchingToUnloaded.Add(OnSwitchingToUnloaded);
            GameEvents.onLevelWasLoaded.Add(OnLevelWasLoaded);
            GameEvents.onGameSceneLoadRequested.Add(OnSceneLoadRequested);
            GameEvents.onGUIApplicationLauncherReady.Add(OnLauncherReady);
            GameEvents.OnVesselRecoveryRequested.Add(OnRecoveryRequested);
            GameEvents.OnRevertToPrelaunchFlightState.Add(OnRevertToPrelaunch);
            GameEvents.OnRevertToLaunchFlightState.Add(OnRevertToLaunch);
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnUnitySceneLoaded;
            Application.logMessageReceived += OnLog;

            if (!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "0Harmony"))
            {
                Log.Info("Harmony not installed - loading-screen transitions off");
                return;
            }
            try
            {
                HarmonyHook.Install();
                Log.Info("loading-screen transitions ready");
            }
            catch (Exception e)
            {
                Log.Warn("could not hook scene loading, transitions off: " + e.Message);
            }
        }

        private void OnDestroy()
        {
            if (instance != this) return;
            GameEvents.onVesselSwitchingToUnloaded.Remove(OnSwitchingToUnloaded);
            GameEvents.onLevelWasLoaded.Remove(OnLevelWasLoaded);
            GameEvents.onGameSceneLoadRequested.Remove(OnSceneLoadRequested);
            GameEvents.onGUIApplicationLauncherReady.Remove(OnLauncherReady);
            GameEvents.OnVesselRecoveryRequested.Remove(OnRecoveryRequested);
            GameEvents.OnRevertToPrelaunchFlightState.Remove(OnRevertToPrelaunch);
            GameEvents.OnRevertToLaunchFlightState.Remove(OnRevertToLaunch);
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnUnitySceneLoaded;
            Application.logMessageReceived -= OnLog;
            if (audioHeld) AudioListener.volume = GameSettings.MASTER_VOLUME;
        }

        /// <summary>Any scene change: KSP's loading screen is drawn normally again (under our card
        /// when the change is ours). Where the frozen frame is drawn under the UI cameras it would
        /// cover the frame instead, so there it stays off through our own load.</summary>
        private void OnSceneLoadRequested(GameScenes scene)
        {
            RestoreMask();
            if (loadIssued && phase == Phase.Loading && overlay != null && overlay.FrozenUnderUi) SuppressMask();
            if (stockEndPending) { stockEndPending = false; Log.Info("next scene requested before KSP's loading screen ended"); }
            if (phase == Phase.Loading && loadIssued && targetLoaded && scene == targetScene)
            {
                // The new scene is being loaded again while we wait for it (KRASH reverting an
                // unfinished simulation restarts the game from its Start()): wait for that load,
                // the first one's objects are about to be destroyed.
                Log.Info("the " + scene + " scene is being loaded again by the game or another mod - waiting for that load");
                targetLoaded = false;
                awaitReload = true;
                sceneArrived = false;
                sceneHudHidden = false;
                usableFrames = 0;
                settle = 0;
            }
        }

        private void OnUnitySceneLoaded(UnityEngine.SceneManagement.Scene s, UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            if (mode == UnityEngine.SceneManagement.LoadSceneMode.Additive || !loadIssued || phase != Phase.Loading
                || s.buildIndex != (int)targetScene) return;
            targetLoaded = true;
            if (awaitReload)
            {
                awaitReload = false;
                Log.Info("the " + targetScene + " scene was loaded again");
            }
        }

        private void OnSwitchingToUnloaded(Vessel from, Vessel to)
        {
            switchTarget = to;
            switchFrame = Time.frameCount;
        }

        private void OnLevelWasLoaded(GameScenes scene)
        {
            if (loadIssued && scene == targetScene && !awaitReload) sceneArrived = true;
            canvasScanFrame = 0;
            if (phase != Phase.Idle) hudSceneFrame = Time.frameCount;
        }

        private int hudSceneFrame = -1;

        /// <summary>The new scene's mods start with their HUDs on (they never saw the onHideUI fired
        /// before the load, e.g. RemoteTech's per-scene core): it is fired again a few times after
        /// the scene loads, for those that set up late too.</summary>
        private void HideModHuds()
        {
            if (hudSceneFrame < 0) return;
            if (!uiHidden || phase == Phase.Idle) { hudSceneFrame = -1; return; }
            int f = Time.frameCount - hudSceneFrame;
            if (f == 1 || f == 5 || f == 30 || f == 120 || f == 300)
            {
                try { GameEvents.onHideUI.Fire(); } catch (Exception e) { Log.Warn("hide HUDs: " + e.Message); }
            }
            if (f > 300) hudSceneFrame = -1;
        }

        /// <summary>Harmony prefix body: false = the original LoadScene is skipped (we run it later).</summary>
        internal static bool AllowLoadScene(GameScenes scene)
        {
            if (bypass) { bypass = false; return true; }
            if (instance == null) return true;
            try { return !instance.TryStart(scene); }
            catch (Exception e) { Log.Warn("transition not started: " + e); return true; }
        }

        private bool TryStart(GameScenes scene)
        {
            if (phase == Phase.Depart || phase == Phase.Capture || phase == Phase.PendingLoad)
                return true;   // a second request while we are leaving: already on its way
            if (phase == Phase.ArriveKsc && qsHold)
            {
                // QuickStart's Tracking Station route loads the buffer scene first, the target next
                if (scene == GameScenes.LOADINGBUFFER) return true;
                if (TryJoinQuickStart(scene)) return true;
            }
            if (phase != Phase.Idle) return false;
            // a save (or the quicksave) loaded from inside a game: it starts at the Space Center or
            // in flight, from whatever scene the player was in
            if (Time.frameCount - gameLoadFrame < 600 && HighLogic.LoadedScene != GameScenes.MAINMENU
                && (scene == GameScenes.SPACECENTER || scene == GameScenes.FLIGHT))
            {
                gameLoadFrame = -100000;
                if (TryStartGameLoad(scene)) return true;
            }
            if (scene == GameScenes.FLIGHT && (HighLogic.LoadedScene == GameScenes.SPACECENTER || HighLogic.LoadedScene == GameScenes.TRACKSTATION))
                return FlightDriver.StartupBehaviour == FlightDriver.StartupBehaviours.NEW_FROM_FILE
                    ? TryStartLaunchFromBase() : TryStartFromBase();
            if (HighLogic.LoadedScene == GameScenes.SPACECENTER && (scene == GameScenes.EDITOR || scene == GameScenes.TRACKSTATION))
                return TryStartFromKsc(scene);
            if (scene == GameScenes.MAINMENU && (HighLogic.LoadedScene == GameScenes.FLIGHT || HighLogic.LoadedScene == GameScenes.SPACECENTER
                                                 || HighLogic.LoadedScene == GameScenes.TRACKSTATION || HighLogic.LoadedScene == GameScenes.EDITOR))
                return TryStartQuit();
            if (HighLogic.LoadedScene == GameScenes.EDITOR && scene == GameScenes.FLIGHT)
                return FlightDriver.StartupBehaviour == FlightDriver.StartupBehaviours.NEW_FROM_FILE
                    ? TryStartLaunch() : TryStartEditorToVessel();
            if (HighLogic.LoadedScene == GameScenes.EDITOR && scene == GameScenes.TRACKSTATION)
                return TryStartEditorStatic(GameScenes.TRACKSTATION, Kind.EditorToTracking);
            if (HighLogic.LoadedScene == GameScenes.EDITOR && scene == GameScenes.EDITOR)
                return TryStartEditorStatic(GameScenes.EDITOR, Kind.EditorSwitch);
            if (HighLogic.LoadedScene == GameScenes.TRACKSTATION && scene == GameScenes.EDITOR)
                return TryStartTrackingToKsc(GameScenes.EDITOR);
            if (HighLogic.LoadedScene == GameScenes.EDITOR && scene == GameScenes.SPACECENTER)
                return TryStartEditorExit();
            if (HighLogic.LoadedScene == GameScenes.TRACKSTATION && scene == GameScenes.SPACECENTER)
                return TryStartTrackingToKsc();
            if (HighLogic.LoadedScene == GameScenes.MAINMENU && scene == GameScenes.SPACECENTER)
                return TryStartSaveLoad();
            if (HighLogic.LoadedScene != GameScenes.FLIGHT) return false;

            Vessel v = FlightGlobals.ActiveVessel;
            FlightCamera fc = FlightCamera.fetch;
            if (v == null || v.mainBody == null || fc == null || fc.GetPivot() == null || ScaledCamera.Instance == null) return false;

            S = Settings.Load();
            if (!S.enabled) return false;
            if (scene == GameScenes.SPACECENTER && S.spaceCenterTransition)
            {
                BeginBase(v, fc, GameScenes.SPACECENTER, "Kerbal Space Center");
                return true;
            }
            if (scene == GameScenes.TRACKSTATION && S.trackingStationTransition)
            {
                BeginBase(v, fc, GameScenes.TRACKSTATION, "Tracking Station");
                return true;
            }
            if (scene == GameScenes.EDITOR && S.editorTransition)
            {
                BeginFlightToEditor(v, fc);
                return true;
            }
            if (scene == GameScenes.FLIGHT && S.vesselSwitchTransition && Time.frameCount - revertLaunchFrame < 10
                && BeginRevertToLaunch(v, fc))
                return true;
            if (scene == GameScenes.FLIGHT && S.vesselSwitchTransition && switchTarget != null
                && switchFrame == Time.frameCount && switchTarget != v && switchTarget.mainBody != null)
            {
                Vessel target = switchTarget;
                switchTarget = null;
                BeginSwitch(v, fc, target);
                return true;
            }
            return false;
        }

        /// <summary>Space Center (vessel marker, launch pad / runway) or Tracking Station "Fly":
        /// both save and call FlightDriver.StartAndFocusVessel(file, index into FlightGlobals.Vessels).</summary>
        private bool TryStartFromBase()
        {
            S = Settings.Load();
            bool ksc = HighLogic.LoadedScene == GameScenes.SPACECENTER;
            if (!S.enabled || !(ksc ? S.flyFromSpaceCenter : S.flyFromTrackingStation)) return false;
            if (FlightDriver.StartupBehaviour != FlightDriver.StartupBehaviours.RESUME_SAVED_FILE
                && FlightDriver.StartupBehaviour != FlightDriver.StartupBehaviours.RESUME_SAVED_CACHE) return false;
            int idx = FlightDriver.FocusVesselAfterLoad;
            var list = FlightGlobals.Vessels;
            if (list == null || idx < 0 || idx >= list.Count) return false;
            Vessel target = list[idx];
            if (target == null || target.mainBody == null || ScaledCamera.Instance == null) return false;

            CelestialBody home = FlightGlobals.GetHomeBody();
            if (ksc)
            {
                if (FlightCamera.fetch == null) return false;
                PrepareTarget(target);
                Log.Info("Space Center -> " + target.vesselName + " (" + target.mainBody.bodyName + ", " + target.situation + ")");
                BeginFromKscCamera(GameScenes.FLIGHT, Kind.VesselSwitch);
                return true;
            }
            else
            {
                PlanetariumCamera pc = PlanetariumCamera.fetch;
                if (pc == null) return false;
                PrepareTarget(target);
                var r = new PlanetariumRig(S, pc);
                Vector3d a0 = ScaledSpace.ScaledToLocalSpace(pc.transform.position);
                Log.Info("Tracking Station -> " + target.vesselName + " (" + target.mainBody.bodyName + ", " + target.situation + ")");
                BeginCommon(r, () => a0, () => PlanetariumCamera.fetch == pc, NearestBody(a0, home), 10.0, false, GameScenes.FLIGHT, Kind.VesselSwitch);
                return true;
            }
        }

        /// <summary>Space Center departures: the persistent flight camera, nested under
        /// SpaceCenterCamera2 (paused while we fly), driven from its current spot.</summary>
        private void BeginFromKscCamera(GameScenes scene, Kind k)
        {
            FlightCamera fc = FlightCamera.fetch;
            var scc = UnityEngine.Object.FindObjectOfType<SpaceCenterCamera2>();
            var r = new CameraRig(S, fc) { HandBackOnLeave = false };
            Vector3d a0 = (Vector3d)fc.transform.position;
            if (scc != null) { scc.enabled = false; reenableOnFail = scc; }
            CelestialBody home = FlightGlobals.GetHomeBody();
            CelestialBody from = FlightGlobals.currentMainBody != null ? FlightGlobals.currentMainBody : home;
            BeginCommon(r, () => a0, () => FlightCamera.fetch == fc, from, 10.0, false, scene, k);
        }

        /// <summary>Space Center -> VAB / SPH (zoom up to the building's facade) or -> Tracking
        /// Station (into orbit, ending on the exact view the Tracking Station opens with).</summary>
        private bool TryStartFromKsc(GameScenes scene)
        {
            S = Settings.Load();
            if (!S.enabled) return false;
            FlightCamera fc = FlightCamera.fetch;
            if (fc == null || ScaledCamera.Instance == null) return false;
            CelestialBody home = FlightGlobals.GetHomeBody();
            if (home == null) return false;
            switchVessel = null;
            framedBody = null;
            lowerThird = true;

            if (scene == GameScenes.EDITOR)
            {
                if (!S.editorTransition) return false;
                EditorFacility f = EditorDriver.editorFacility;
                Vector3d camPos = (Vector3d)fc.transform.position;
                if (!FacadePose(f, home, camPos, out FacadeShot fs)) return false;
                titleText = FacilityName(fs.Fac, f == EditorFacility.SPH ? Loc.Stock("#autoLOC_6001661", "Spaceplane Hangar") : Loc.Stock("#autoLOC_6001660", "Vehicle Assembly Building"));
                detailText = SafeDate();
                noRise = true;
                travelBody = home;
                // the flight curves around the building's middle (from its far side it goes round,
                // not through it), looking at the facade
                Vector3d mid = fs.Mid, look = fs.Look, end = fs.End;
                Quaternion endRot = fs.Rot;
                double tan0 = fs.Tan;
                travelCenter = () => mid;
                travelSubject = () => look;
                departTarget = anchor => new CamPose(end - anchor, endRot, tan0);
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture, "Space Center -> {0} ({1}; {2:F0} m from the camera)",
                    titleText, fs.Describe, (end - camPos).magnitude));
                BeginFromKscCamera(GameScenes.EDITOR, Kind.Editor);
                return true;
            }

            if (!S.trackingFromSpaceCenter) return false;
            PlanetariumCamera pc = PlanetariumCamera.fetch;
            if (pc == null) return false;
            // the Tracking Station opens over the Space Center's side of the planet: it keeps the
            // planetarium camera's last heading, which could be the far side - the flight then
            // swung half way round the planet to unbuilt terrain
            AimTrackingOpening(pc, KscSite(home) - home.position, "the Space Center");
            Vector3d tsCam = TrackingStationOpening(pc, home, out Quaternion tsRot, out double tsTan);
            titleText = Loc.Stock("#autoLOC_148274", "Tracking Station");
            detailText = ArrivalText.BodyName(home) + "\n" + SafeDate();
            noRise = false;
            travelBody = home;
            travelCenter = null;
            travelSubject = () => home.position;
            departTarget = anchor => new CamPose(tsCam - anchor, tsRot, tsTan);
            Log.Info("Space Center -> Tracking Station");
            BeginFromKscCamera(GameScenes.TRACKSTATION, Kind.KscToTracking);
            return true;
        }

        /// <summary>
        /// Where the Tracking Station's view opens: it re-targets the planetarium camera on the
        /// home planet and keeps its last heading, pitch and distance (PlanetariumCamera persists),
        /// pivot = AngleAxis(hdg + InverseRotAngle, up) * AngleAxis(pitch, right), camera
        /// = pivot * back * distance (scaled units), looking at the planet.
        /// </summary>
        /// <summary>Sets the planetarium camera's heading and pitch so the Tracking Station opens
        /// with the camera on a given side of the planet (the inverse of TrackingStationOpening).</summary>
        private static void AimTrackingOpening(PlanetariumCamera pc, Vector3d side, string what)
        {
            try
            {
                if (side.sqrMagnitude < 1.0) return;
                Vector3d d = side.normalized;
                double pitch = Math.Asin(Clamp(d.y, -1.0, 1.0));
                double hdgDeg = Math.Atan2(-d.x, -d.z) * 180.0 / Math.PI - Planetarium.InverseRotAngle;
                float h0 = pc.camHdg, p0 = pc.camPitch;
                pc.camHdg = (float)(hdgDeg * Math.PI / 180.0);
                pc.camPitch = Mathf.Clamp((float)pitch, pc.minPitch, pc.maxPitch);
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "the Tracking Station opens over {0}: heading {1:F0} -> {2:F0} deg, pitch {3:F0} -> {4:F0} deg",
                    what, h0 * Mathf.Rad2Deg, pc.camHdg * Mathf.Rad2Deg, p0 * Mathf.Rad2Deg, pc.camPitch * Mathf.Rad2Deg));
            }
            catch (Exception e) { Log.Warn("aiming the Tracking Station: " + e.Message); }
        }

        private static Vector3d TrackingStationOpening(PlanetariumCamera pc, CelestialBody home, out Quaternion rot, out double tanV)
        {
            float inv = ScaledSpace.InverseScaleFactor;
            float minR = (float)home.Radius * inv * 2f;
            float dist = Mathf.Clamp(pc.Distance, Mathf.Max(pc.minDistance, minR), pc.maxDistance);
            Quaternion hdg = Quaternion.AngleAxis(pc.camHdg * Mathf.Rad2Deg + (float)Planetarium.InverseRotAngle, Vector3.up);
            rot = hdg * Quaternion.AngleAxis(pc.camPitch * Mathf.Rad2Deg, Vector3.right);
            Camera c = pc.GetComponent<Camera>();
            float fov = c != null ? c.fieldOfView : 60f;
            tanV = Math.Tan(fov * 0.5 * Math.PI / 180.0);
            return home.position + (Vector3d)(rot * Vector3.back) * ((double)dist * ScaledSpace.ScaleFactor);
        }

        /// <summary>VAB / SPH -> launch site: the bars and the card come in over the editor, the
        /// frame freezes; in the flight scene the camera starts at the building's entrance and
        /// flies to the new craft.</summary>
        private bool TryStartLaunch()
        {
            S = Settings.Load();
            if (!S.enabled || !S.launchTransition) return false;
            if (FlightDriver.StartupBehaviour != FlightDriver.StartupBehaviours.NEW_FROM_FILE) return false;
            CelestialBody home = FlightGlobals.GetHomeBody();
            string name = null;
            try { if (EditorLogic.fetch != null && EditorLogic.fetch.ship != null) name = EditorLogic.fetch.ship.shipName; } catch { }
            if (string.IsNullOrEmpty(name)) name = Loc.T("NewVessel");
            launchFacility = EditorDriver.editorFacility;
            titleText = name;
            detailText = SiteLabel(FlightDriver.LaunchSiteName) + "\n" + SafeDate();
            switchVessel = null;
            framedBody = null;
            lowerThird = true;
            staticDepart = true;
            launchCarry = false;
            baseCarry = false;
            doorLook = PlanDoorLook(launchFacility);
            Log.Info("launching " + name + " from " + launchFacility + " to " + FlightDriver.LaunchSiteName);
            BeginCommon(new NullDriver(), () => Vector3d.zero, () => true, home, 10.0, false, GameScenes.FLIGHT, Kind.Launch);
            return true;
        }

        // Launch from the VAB / SPH: before the card freezes the editor, the camera turns (and moves
        // in a little) to look out of the building's open doors, towards the launch pad / runway.
        private bool doorLook;
        private Transform doorCam;
        private Vector3 doorFromPos, doorToPos;
        private double doorFromTan, doorToTan;
        // the door look's end against the pad, carried into the flight scene's opening shot
        private bool launchCarry;
        private Vector3 launchRelPos;
        private Quaternion launchRelRot;
        private double launchTan;
        private Quaternion doorFromRot, doorToRot;
        private Behaviour[] doorCamDrivers;

        /// <summary>Finds the open side of the building: rays from the middle of the build space out
        /// in 72 directions at a few heights against the building's colliders (the craft's own parts
        /// left out); the doors are the widest run of directions that reach far or nothing. The
        /// camera's end pose: halfway from the middle towards the doors, at the opening's height,
        /// looking straight out. vabDoorHeading / sphDoorHeading override the direction.</summary>
        private bool PlanDoorLook(EditorFacility fac)
        {
            doorCamDrivers = null;
            try
            {
                if (S.launchDoorSeconds <= 0f) return false;
                EditorCamera ec = EditorCamera.Instance;
                Camera c = ec != null ? ec.cam : null;
                if (c == null) c = Camera.main;
                if (c == null) { Log.Info("door look: no editor camera"); return false; }
                EditorBounds eb = EditorBounds.Instance;
                Bounds cb = eb != null ? eb.constructionBounds : new Bounds(Vector3.zero, new Vector3(60f, 60f, 60f));
                Vector3 centre = cb.center;
                float floorY = cb.min.y;
                if (Physics.Raycast(new Vector3(centre.x, cb.max.y, centre.z), Vector3.down, out RaycastHit fh, cb.size.y * 2f + 50f, ~0, QueryTriggerInteraction.Ignore)
                    && !IsPart(fh.collider))
                    floorY = fh.point.y;
                const int N = 72;
                float[] heights = { 3f, 8f, 15f, 25f, 40f };
                const float far = 600f;
                var reach = new float[heights.Length, N];
                int hitsAny = 0;
                for (int h = 0; h < heights.Length; h++)
                    for (int i = 0; i < N; i++)
                    {
                        Vector3 o = new Vector3(centre.x, floorY + heights[h], centre.z);
                        Vector3 d = Quaternion.AngleAxis(i * 360f / N, Vector3.up) * Vector3.forward;
                        float r = far;
                        foreach (RaycastHit hit in Physics.RaycastAll(o, d, far, ~0, QueryTriggerInteraction.Ignore))
                        {
                            if (hit.collider == null || IsPart(hit.collider)) continue;
                            if (hit.distance < r) r = hit.distance;
                        }
                        if (r < far) hitsAny++;
                        reach[h, i] = r;
                    }
                // per direction: the best reach over the heights, and the heights it got out at
                var best = new float[N];
                for (int i = 0; i < N; i++)
                    for (int h = 0; h < heights.Length; h++) best[i] = Math.Max(best[i], reach[h, i]);
                float wall = float.MaxValue;
                for (int i = 0; i < N; i++) wall = Math.Min(wall, best[i]);
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < N; i += 6) sb.Append(string.Format(System.Globalization.CultureInfo.InvariantCulture, " {0}:{1:F0}", i * 5, best[i]));
                Diag(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "door look ({0}): build space centre {1}, floor {2:F1}, {3} of {4} rays hit the building; reach by heading (deg:m){5}",
                    fac, centre, floorY, hitsAny, heights.Length * N, sb));

                Vector3 camFwd = c.transform.forward;
                Diag(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "door look: the editor camera faces heading {0:F0} deg (pitch {1:F0})",
                    Mathf.Atan2(camFwd.x, camFwd.z) * Mathf.Rad2Deg, Mathf.Asin(Mathf.Clamp(camFwd.y, -1f, 1f)) * Mathf.Rad2Deg));
                float headingDeg;
                float overrideDeg = fac == EditorFacility.SPH ? S.sphDoorHeading : S.vabDoorHeading;
                float meshDeg = FindLaunchSite(centre, cb, fac, out Vector3 lookAt, out bool padFound);
                if (!float.IsNaN(overrideDeg)) headingDeg = overrideDeg;
                else if (hitsAny < N && !float.IsNaN(meshDeg)) headingDeg = meshDeg;
                else
                {
                    if (hitsAny < N) { Log.Info("door look: too few building colliders and no door meshes to find the doors - no camera move"); return false; }
                    // the widest run of "open" directions (reach well beyond the walls)
                    float open = Math.Max(2.5f * wall, 0.5f * far);
                    int bestStart = -1, bestLen = 0;
                    for (int i = 0; i < N; i++)
                    {
                        if (best[i] < open || best[(i + N - 1) % N] >= open) continue;   // run starts here
                        int len = 0;
                        while (len < N && best[(i + len) % N] >= open) len++;
                        if (len > bestLen) { bestLen = len; bestStart = i; }
                    }
                    if (bestStart < 0 || bestLen >= N - 2) { Log.Info("door look: no single opening found - no camera move"); return false; }
                    headingDeg = (bestStart + (bestLen - 1) * 0.5f) * 360f / N;
                }
                Vector3 dir = Quaternion.AngleAxis(headingDeg, Vector3.up) * Vector3.forward;
                int k = Mathf.RoundToInt(headingDeg / (360f / N)) % N;
                if (k < 0) k += N;
                // the opening's height: the mean of the heights that get out along it
                float hy = 0f; int hn = 0;
                for (int h = 0; h < heights.Length; h++) if (reach[h, k] >= Math.Max(2.5f * wall, 0.5f * far)) { hy += heights[h]; hn++; }
                float eye = hn > 0 && hn < heights.Length ? hy / hn : Math.Min(15f, 0.3f * cb.size.y);
                // how far the doors are: the nearest wall either side of the opening
                float doorDist = float.MaxValue;
                for (int j = -12; j <= 12; j++)
                {
                    int ii = ((k + j) % N + N) % N;
                    float a = Math.Abs(j) * 360f / N * Mathf.Deg2Rad;
                    for (int h = 0; h < heights.Length; h++)
                        if (reach[h, ii] < far) doorDist = Math.Min(doorDist, reach[h, ii] * Mathf.Cos(a));
                }
                if (doorDist == float.MaxValue || doorDist < 5f) doorDist = Math.Max(10f, Vector3.Scale(cb.extents, new Vector3(Math.Abs(dir.x), 0f, Math.Abs(dir.z))).magnitude);
                doorCam = c.transform;
                doorFromPos = doorCam.position;
                doorFromRot = doorCam.rotation;
                doorToPos = new Vector3(centre.x, floorY + eye, centre.z) + dir * (0.5f * doorDist);
                // the move must not run through the building: stop at the first wall on the way
                Vector3 doorToDir = doorToPos - doorFromPos;
                float doorLen = doorToDir.magnitude;
                if (doorLen > 1f)
                {
                    try
                    {
                        foreach (RaycastHit hit in Physics.RaycastAll(doorFromPos, doorToDir.normalized, doorLen - 1f, ~0, QueryTriggerInteraction.Ignore))
                        {
                            if (hit.collider == null || IsPart(hit.collider)) continue;
                            doorToPos = doorFromPos + doorToDir.normalized * Math.Max(1f, Math.Min(doorLen, hit.distance - 1f));
                            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                "door look: stopped at '{0}' ({1:F1} m in)", hit.collider.gameObject.name, (doorToPos - doorFromPos).magnitude));
                            break;
                        }
                    }
                    catch (Exception e) { Log.Warn("door look raycast: " + e.Message); }
                }
                doorToRot = Quaternion.LookRotation(dir, Vector3.up);
                doorFromTan = Math.Tan(c.fieldOfView * 0.5 * Math.PI / 180.0);
                doorToTan = Math.Tan(S.cameraFov * 0.5 * Math.PI / 180.0);
                launchCarry = false;
                if (float.IsNaN(overrideDeg) && !float.IsNaN(meshDeg) && hitsAny < N && !float.IsNaN(lookAt.x))
                {
                    // at the launch site itself, out through the doors - framed as the flight scene's
                    // opening shot frames the craft (just below the middle, at its FOV)
                    Vector3 to = lookAt - doorToPos;
                    if (to.sqrMagnitude > 1f)
                    {
                        Vector3d ray = ShotSolver.Ray(0.0, -0.05, doorToTan, c.aspect);
                        doorToRot = ShotSolver.AimAnyRay((Vector3d)to, ray, (Vector3d)Vector3.up);
                    }
                    if (padFound)
                    {
                        // the pose against the pad (forward = from the pad towards the building), for the
                        // flight scene to open on the same view of the real pad
                        Vector3 fw = centre - lookAt; fw.y = 0f;
                        if (fw.sqrMagnitude > 1f)
                        {
                            Quaternion F = Quaternion.LookRotation(fw.normalized, Vector3.up);
                            launchRelPos = Quaternion.Inverse(F) * (doorToPos - lookAt);
                            launchRelRot = Quaternion.Inverse(F) * doorToRot;
                            launchTan = doorToTan;
                            launchCarry = true;
                            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                "door look: ends {0:F0} m from the pad, {1:F0} m above its deck - the flight scene opens on the same view",
                                new Vector3(launchRelPos.x, 0f, launchRelPos.z).magnitude, launchRelPos.y));
                        }
                    }
                }
                // the editor's own camera control would pull it back every frame
                var drivers = new System.Collections.Generic.List<Behaviour>();
                foreach (Behaviour b in new Behaviour[] { UnityEngine.Object.FindObjectOfType<VABCamera>(), UnityEngine.Object.FindObjectOfType<SPHCamera>() })
                    if (b != null && b.enabled) { b.enabled = false; drivers.Add(b); }
                doorCamDrivers = drivers.ToArray();
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "door look: doors at heading {0:F0} deg{1}, {2:F0} m out, opening ~{3:F0} m up; camera from {4} to {5} over {6:F1} s",
                    headingDeg, float.IsNaN(overrideDeg) ? "" : " (setting)", doorDist, eye, doorFromPos, doorToPos, S.launchDoorSeconds));
                return true;
            }
            catch (Exception e) { Log.Warn("door look: " + e.Message); return false; }
        }

        /// <summary>Where the launch site is in the editor scene: the scenery outside the building
        /// (the backdrop seen through the doors - the pad / runway with its surroundings). First
        /// renderers named for the facility's site (VAB: "pad" / "launch", SPH: "runway"), then
        /// "door", else the direction the far scenery clusters in (the backdrop is only modelled
        /// where the doors look out). Returns the heading (deg, NaN if none) and the point to look
        /// at (NaN when only a direction is known). Logs what it found.</summary>
        // A launch from the Space Center / Tracking Station (Kerbal Construction Time): the camera that
        // was left, against the home planet (its own rotating frame), so the flight scene opens on it.
        private bool baseCarry;
        private Vector3d baseCarryRel;
        private Quaternion baseCarryRot;
        private double baseCarryTan;

        private void CaptureBaseView(CelestialBody home)
        {
            baseCarry = false;
            try
            {
                if (home == null) return;
                Vector3d cam;
                Quaternion rot;
                float fov;
                if (HighLogic.LoadedScene == GameScenes.TRACKSTATION)
                {
                    PlanetariumCamera pc = PlanetariumCamera.fetch;
                    Camera c = pc != null ? pc.GetComponent<Camera>() : null;
                    if (pc == null || c == null) return;
                    cam = ScaledSpace.ScaledToLocalSpace(pc.transform.position);
                    rot = pc.transform.rotation;
                    fov = c.fieldOfView;
                }
                else
                {
                    FlightCamera fc = FlightCamera.fetch;
                    if (fc == null) return;
                    cam = (Vector3d)fc.transform.position;
                    rot = fc.transform.rotation;
                    Camera c = fc.mainCamera != null ? fc.mainCamera : Camera.main;
                    fov = c != null ? c.fieldOfView : fc.FieldOfView;
                }
                Quaternion inv = Quaternion.Inverse(BodyRotation(home));
                baseCarryRel = (Vector3d)(inv * (Vector3)(cam - home.position));
                baseCarryRot = inv * rot;
                baseCarryTan = Math.Tan(fov * 0.5 * Math.PI / 180.0);
                baseCarry = true;
            }
            catch (Exception e) { Log.Warn("launch view: " + e.Message); }
        }

        /// <summary>The view left at the Space Center / Tracking Station, on the real planet now.</summary>
        private bool BaseCarryPose(Vessel v, Vector3d anchor, out CamPose pose)
        {
            pose = default(CamPose);
            baseCarry = false;
            try
            {
                CelestialBody home = FlightGlobals.GetHomeBody();
                if (home == null || v == null || v.mainBody != home) return false;
                Quaternion q = BodyRotation(home);
                Vector3d cam = home.position + (Vector3d)(q * (Vector3)baseCarryRel);
                pose = new CamPose(cam - anchor, q * baseCarryRot, baseCarryTan);
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "launch shot: the view that was left, {0:F1} km from the craft", (cam - anchor).magnitude / 1000.0));
                return true;
            }
            catch (Exception e) { Log.Warn("launch view: " + e.Message); return false; }
        }

        /// <summary>"pad" as a word ("obj_pad", "ksp_pad_tank", "launchpad"), not inside another one
        /// ("sciNotepad").</summary>
        private static bool IsPadName(string lower)
        {
            if (lower.Contains("launchpad") || lower.Contains("launch_pad")) return true;
            for (int i = lower.IndexOf("pad", StringComparison.Ordinal); i >= 0; i = lower.IndexOf("pad", i + 1, StringComparison.Ordinal))
            {
                bool before = i == 0 || !char.IsLetter(lower[i - 1]);
                bool after = i + 3 >= lower.Length || !char.IsLetter(lower[i + 3]);
                if (before && after) return true;
            }
            return false;
        }

        private float FindLaunchSite(Vector3 centre, Bounds cb, EditorFacility fac, out Vector3 lookAt, out bool padFound)
        {
            padFound = false;
            lookAt = new Vector3(float.NaN, float.NaN, float.NaN);
            try
            {
                float inside = Math.Max(150f, 2f * Math.Max(cb.extents.x, cb.extents.z));
                var named = new System.Text.StringBuilder();
                var far = new System.Collections.Generic.List<KeyValuePair<string, Bounds>>();
                Renderer door = null;
                double doorSize = 0.0;
                // the editor's backdrop is within a few km; the real Space Center (kept loaded on the
                // planet, 400-700 km from the editor's origin) is not part of it - looking at it put the
                // camera's view into the ground
                const float backdrop = 20000f;
                Vector3 siteSum = Vector3.zero;
                int siteN = 0;
                Renderer pad = null;
                double padSize = 0.0;
                int listed = 0;
                // every loaded scene: with the scene preloaded the editor's objects are not in the
                // "active" one (the first try found no renderers at all)
                Renderer[] all = UnityEngine.Object.FindObjectsOfType<Renderer>();
                int nearCount = 0, farAway = 0;
                foreach (Renderer r in all)
                    {
                        if (r == null || !r.enabled || !r.gameObject.activeInHierarchy || r is ParticleSystemRenderer || r.GetComponentInParent<Part>() != null) continue;
                        Bounds rb = r.bounds;
                        Vector3 d = rb.center - centre;
                        float hdist = new Vector3(d.x, 0f, d.z).magnitude;
                        if (hdist > backdrop) { farAway++; continue; }
                        string n = r.gameObject.name, pn = r.transform.parent != null ? r.transform.parent.name : "";
                        string both = (n + "/" + pn).ToLowerInvariant();
                        bool isPad = IsPadName(both), isRunway = both.Contains("runway");
                        bool isSite = fac == EditorFacility.SPH ? isRunway : isPad;
                        bool isDoor = both.Contains("door");
                        if ((isSite || isDoor || isRunway || isPad) && listed++ < 20)
                            named.Append(string.Format(System.Globalization.CultureInfo.InvariantCulture, " '{0}/{1}' {2:F0} deg {3:F0} m size {4:F0};",
                                pn, n, Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg, hdist, rb.size.magnitude));
                        if (isSite && hdist > inside) { siteSum += rb.center; siteN++; }
                        // the pad itself (the craft stands on its middle): "obj_pad" / a "launchpad" parent
                        if (fac != EditorFacility.SPH && hdist > inside && (n.ToLowerInvariant() == "obj_pad" || pn.ToLowerInvariant().Contains("launchpad"))
                            && rb.size.magnitude > padSize) { padSize = rb.size.magnitude; pad = r; }
                        if (isDoor && hdist > 5f && rb.size.magnitude > doorSize) { doorSize = rb.size.magnitude; door = r; }
                        // far scenery: outside the building, not the whole terrain or the sky
                        if (hdist > inside && rb.size.magnitude < backdrop) far.Add(new KeyValuePair<string, Bounds>(pn + "/" + n, rb));
                        else nearCount++;
                    }
                Diag("door look: " + all.Length + " renderers loaded, " + farAway + " beyond the backdrop (the planet's own Space Center), " + nearCount + " inside / huge; named scenery (" + listed + "):" + (listed > 0 ? named.ToString() : " none"));

                if (siteN > 0)
                {
                    // the middle of the site's pieces (pad, tower, tanks / the runway and its lights);
                    // the pad's deck when it is there
                    lookAt = siteSum / siteN;
                    if (pad != null)
                    {
                        Bounds pb = pad.bounds;
                        lookAt = new Vector3(pb.center.x, pb.max.y, pb.center.z);
                        Diag(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "door look: the pad '{0}/{1}' deck at {2}", pad.transform.parent != null ? pad.transform.parent.name : "", pad.gameObject.name, lookAt));
                    }
                    padFound = pad != null;
                    Vector3 d = lookAt - centre;
                    float h = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
                    Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "door look: the launch site in the scenery: {0} pieces around {1}, at {2:F0} deg, {3:F0} m, {4:F0} m below the build space centre",
                        siteN, lookAt, h, new Vector3(d.x, 0f, d.z).magnitude, centre.y - lookAt.y));
                    return h < 0f ? h + 360f : h;
                }
                if (door != null)
                {
                    Vector3 d = door.bounds.center - centre;
                    float h = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
                    Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture, "door look: the doors: '{0}' at {1:F0} deg", door.gameObject.name, h));
                    return h < 0f ? h + 360f : h;
                }
                // the far scenery's direction (unit vectors, so one big piece does not dominate)
                Vector3 sum = Vector3.zero, pt = Vector3.zero;
                foreach (var kv in far)
                {
                    Vector3 d = kv.Value.center - centre;
                    d.y = 0f;
                    sum += d.normalized;
                    pt += kv.Value.center;
                }
                var farList = new System.Text.StringBuilder();
                for (int i = 0; i < far.Count && i < 15; i++)
                {
                    Vector3 d = far[i].Value.center - centre;
                    farList.Append(string.Format(System.Globalization.CultureInfo.InvariantCulture, " '{0}' {1:F0} deg {2:F0} m;",
                        far[i].Key, Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg, new Vector3(d.x, 0f, d.z).magnitude));
                }
                double agree = far.Count > 0 ? sum.magnitude / far.Count : 0.0;
                Diag(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "door look: {0} renderers outside the building (beyond {1:F0} m), agreeing {2:F2}:{3}", far.Count, inside, agree, farList));
                if (far.Count >= 3 && agree >= 0.5)
                {
                    float h = Mathf.Atan2(sum.x, sum.z) * Mathf.Rad2Deg;
                    lookAt = pt / far.Count;
                    Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture, "door look: the scenery lies at {0:F0} deg", h));
                    return h < 0f ? h + 360f : h;
                }
            }
            catch (Exception e) { Log.Warn("door look: scenery: " + e.Message); }
            return float.NaN;
        }

        private static bool IsPart(Collider c)
        {
            try { return c.GetComponentInParent<Part>() != null; } catch { return false; }
        }

        private void ApplyDoorLook()
        {
            if (doorCam == null) return;
            double s = Overlay.Ease((float)Math.Min(1.0, t / Math.Max(0.1, S.launchDoorSeconds)));
            Vector3 pos = Vector3.Lerp(doorFromPos, doorToPos, (float)s);
            // smooth by itself: through the turn limiter it lagged, overshot as the move stopped and
            // turned back ("a correction" at the end)
            Quaternion rot = Quaternion.Slerp(doorFromRot, doorToRot, (float)s);
            doorCam.SetPositionAndRotation(pos, rot);
            double tan = Math.Exp(Math.Log(doorFromTan) + (Math.Log(doorToTan) - Math.Log(doorFromTan)) * s);
            Camera dc = doorCam.GetComponent<Camera>();
            if (dc != null && tan > 0.0) dc.fieldOfView = (float)(2.0 * Math.Atan(tan) * 180.0 / Math.PI);
        }

        /// <summary>
        /// A new craft launched from the Space Center or the Tracking Station - Kerbal Construction
        /// Time's build list (FlightDriver.StartWithNewLaunch from those scenes). The same as a launch
        /// from the editor: the card over the current view, then the zoom from the VAB / SPH entrance
        /// (the facility KCT sets in HighLogic.CurrentGame.editorFacility) to the new craft.
        /// </summary>
        private bool TryStartLaunchFromBase()
        {
            S = Settings.Load();
            if (!S.enabled || !S.launchTransition) return false;
            CelestialBody home = FlightGlobals.GetHomeBody();
            string name = CraftName(FlightDriver.newShipToLoadPath);
            if (string.IsNullOrEmpty(name)) name = Loc.T("NewVessel");
            launchFacility = HighLogic.CurrentGame != null ? HighLogic.CurrentGame.editorFacility : EditorFacility.VAB;
            titleText = name;
            detailText = SiteLabel(FlightDriver.LaunchSiteName) + "\n" + SafeDate();
            switchVessel = null;
            framedBody = null;
            lowerThird = true;
            staticDepart = true;
            carryValid = false;
            launchCarry = false;
            CaptureBaseView(home);
            Log.Info("launching " + name + " (" + launchFacility + ") to " + FlightDriver.LaunchSiteName + " from the "
                     + (HighLogic.LoadedScene == GameScenes.SPACECENTER ? "Space Center" : "Tracking Station"));
            BeginCommon(new NullDriver(), () => Vector3d.zero, () => true, home, 10.0, false, GameScenes.FLIGHT, Kind.Launch);
            return true;
        }

        private static string ModeName(Game g)
        {
            switch (g.Mode)
            {
                case Game.Modes.CAREER: return Loc.Stock("#autoLOC_190722", "Career");
                case Game.Modes.SCIENCE_SANDBOX: return Loc.Stock("#autoLOC_190714", "Science");
                case Game.Modes.SANDBOX: return Loc.Stock("#autoLOC_190706", "Sandbox");
                default: return null;
            }
        }

        // quit to the main menu: the camera pulls straight back along its view, gathering speed
        private bool pullBack;
        private double pullFrom, pullTo;
        private const double PullSeconds = 3.0;

        /// <summary>Flight / Space Center / Tracking Station / VAB / SPH -> main menu: the camera
        /// pulls straight back along its view, gathering speed, until the planet is a speck (the
        /// editor: no camera move); the card "Leaving <save>" holds while the menu loads, then
        /// dissolves into it.</summary>
        private bool TryStartQuit()
        {
            S = Settings.Load();
            if (!S.enabled || !S.mainMenuTransition) return false;
            Game g = HighLogic.CurrentGame;
            if (g == null) return false;
            string mode = ModeName(g);
            if (mode == null) return false;   // missions, scenarios, tutorials
            CelestialBody home = FlightGlobals.GetHomeBody();
            if (home == null) return false;
            string name = HighLogic.SaveFolder;
            if (string.IsNullOrEmpty(name)) name = g.Title;
            if (string.IsNullOrEmpty(name)) name = "Kerbal Space Program";
            string date = SafeDate();
            titleText = Loc.T("LeavingSave", name);
            detailText = mode + (string.IsNullOrEmpty(date) ? "" : "   \u00b7   " + date);
            framedBody = null;
            lowerThird = true;
            switchVessel = null;
            carryValid = false;
            travelBody = home;
            travelCenter = null;
            switch (HighLogic.LoadedScene)
            {
                case GameScenes.FLIGHT:
                    {
                        Vessel v = FlightGlobals.ActiveVessel;
                        FlightCamera fc = FlightCamera.fetch;
                        if (v == null || v.mainBody == null || fc == null || fc.GetPivot() == null || ScaledCamera.Instance == null) goto default;
                        travelBody = v.mainBody;
                        pullBack = true;
                        Log.Info("quitting to the main menu from " + v.vesselName);
                        BeginFromFlight(v, fc, GameScenes.MAINMENU, Kind.ToMainMenu);
                        return true;
                    }
                case GameScenes.SPACECENTER:
                    if (FlightCamera.fetch == null || ScaledCamera.Instance == null) goto default;
                    pullBack = true;
                    Log.Info("quitting to the main menu from the Space Center");
                    BeginFromKscCamera(GameScenes.MAINMENU, Kind.ToMainMenu);
                    return true;
                case GameScenes.TRACKSTATION:
                    {
                        PlanetariumCamera pc = PlanetariumCamera.fetch;
                        if (pc == null || ScaledCamera.Instance == null) goto default;
                        var r = new PlanetariumRig(S, pc);
                        Vector3d a0 = ScaledSpace.ScaledToLocalSpace(pc.transform.position);
                        pullBack = true;
                        Log.Info("quitting to the main menu from the Tracking Station");
                        BeginCommon(r, () => a0, () => PlanetariumCamera.fetch == pc, NearestBody(a0, home), 10.0, false, GameScenes.MAINMENU, Kind.ToMainMenu);
                        return true;
                    }
                default:
                    staticDepart = true;
                    Log.Info("quitting to the main menu from the " + HighLogic.LoadedScene);
                    BeginCommon(new NullDriver(), () => Vector3d.zero, () => true, home, 10.0, false, GameScenes.MAINMENU, Kind.ToMainMenu);
                    return true;
            }
        }

        private static string EditorName(EditorFacility f)
        {
            bool sph = f == EditorFacility.SPH;
            return FacilityName(Facility(sph ? "SpaceplaneHangar" : "VehicleAssemblyBuilding"), sph ? Loc.Stock("#autoLOC_6001661", "Spaceplane Hangar") : Loc.Stock("#autoLOC_6001660", "Vehicle Assembly Building"));
        }

        /// <summary>VAB / SPH -> Tracking Station, or VAB <-> SPH (QuickGoTo and similar mods):
        /// the card comes in over the editor and that frame holds while the scene loads, then
        /// dissolves into the new scene. The Tracking Station opens over the Space Center.</summary>
        private bool TryStartEditorStatic(GameScenes scene, Kind k)
        {
            S = Settings.Load();
            if (!S.enabled || !(scene == GameScenes.TRACKSTATION ? S.trackingStationTransition : S.editorTransition)) return false;
            CelestialBody home = FlightGlobals.GetHomeBody();
            if (home == null) return false;
            if (scene == GameScenes.TRACKSTATION)
            {
                titleText = Loc.Stock("#autoLOC_148274", "Tracking Station");
                detailText = ArrivalText.BodyName(home) + "\n" + SafeDate();
                PlanetariumCamera pc = PlanetariumCamera.fetch;
                if (pc != null) AimTrackingOpening(pc, KscSite(home) - home.position, "the Space Center");
            }
            else
            {
                titleText = EditorName(EditorDriver.editorFacility);
                detailText = Loc.Stock("#autoLOC_6001642", "Kerbal Space Center") + "\n" + SafeDate();
            }
            framedBody = null;
            lowerThird = true;
            switchVessel = null;
            staticDepart = true;
            carryValid = false;
            Log.Info("leaving the editor for the " + titleText);
            BeginCommon(new NullDriver(), () => Vector3d.zero, () => true, home, 10.0, false, scene, k);
            return true;
        }

        /// <summary>VAB / SPH -> a craft already in flight (QuickGoTo's "last vessel":
        /// FlightDriver.StartAndFocusVessel from the editor): the card with the craft's name over
        /// the editor, then the craft's arrival shot in the flight scene, as for a switch.</summary>
        private bool TryStartEditorToVessel()
        {
            S = Settings.Load();
            if (!S.enabled || !S.vesselSwitchTransition) return false;
            if (FlightDriver.StartupBehaviour != FlightDriver.StartupBehaviours.RESUME_SAVED_FILE
                && FlightDriver.StartupBehaviour != FlightDriver.StartupBehaviours.RESUME_SAVED_CACHE) return false;
            ProtoVessel pv = null;
            try
            {
                Game g = FlightDriver.StartupBehaviour == FlightDriver.StartupBehaviours.RESUME_SAVED_CACHE && FlightDriver.FlightStateCache != null
                         ? FlightDriver.FlightStateCache : HighLogic.CurrentGame;
                int idx = FlightDriver.FocusVesselAfterLoad;
                var list = g != null && g.flightState != null ? g.flightState.protoVessels : null;
                if (list != null && idx >= 0 && idx < list.Count) pv = list[idx];
            }
            catch { }
            if (pv == null) return false;
            CelestialBody home = FlightGlobals.GetHomeBody();
            CelestialBody b = null;
            try { b = FlightGlobals.Bodies[pv.orbitSnapShot.ReferenceBodyIndex]; } catch { }
            targetId = pv.vesselID;
            titleText = string.IsNullOrEmpty(pv.vesselName) ? Loc.T("Vessel") : pv.vesselName;
            detailText = ProtoSituation(pv, b) + "\n" + SafeDate();
            switchVessel = null;
            framedBody = null;
            lowerThird = true;
            staticDepart = true;
            carryValid = false;
            Log.Info("editor -> " + titleText + " (" + (b != null ? b.bodyName : "?") + ", " + pv.situation + ")");
            BeginCommon(new NullDriver(), () => Vector3d.zero, () => true, home, 10.0, false, GameScenes.FLIGHT, Kind.VesselSwitch);
            return true;
        }

        private static string ProtoSituation(ProtoVessel pv, CelestialBody b)
        {
            string n = b != null ? ArrivalText.BodyName(b) : "";
            switch (pv.situation)
            {
                case Vessel.Situations.LANDED: return Loc.T("LandedAt", n);
                case Vessel.Situations.SPLASHED: return Loc.T("SplashedAt", n);
                case Vessel.Situations.PRELAUNCH: return Loc.T("ReadyAt", n);
                case Vessel.Situations.FLYING: return Loc.T("FlyingOver", n);
                case Vessel.Situations.SUB_ORBITAL: return Loc.T("SubOrbitalAt", n);
                case Vessel.Situations.ORBITING: return Loc.T("OrbitingBody", n);
                case Vessel.Situations.ESCAPING: return Loc.T("EscapingBody", n);
                case Vessel.Situations.DOCKED: return Loc.T("DockedAt", n);
                default: return n;
            }
        }

        /// <summary>"Revert to launch": the camera flies from the craft to an aerial view of the
        /// launch site, the card holds while the flight scene reloads, then the zoom down to the
        /// craft back on the site, as for a switch to a landed craft. Not for a flight that
        /// started off the ground (stock loading screen then).</summary>
        private bool BeginRevertToLaunch(Vessel v, FlightCamera fc)
        {
            ProtoVessel pv = null;
            try
            {
                Game g = FlightDriver.FlightStateCache;
                int idx = FlightDriver.FocusVesselAfterLoad;
                if (g != null && g.flightState != null && idx >= 0 && idx < g.flightState.protoVessels.Count) pv = g.flightState.protoVessels[idx];
            }
            catch { }
            if (pv == null) return false;
            if (pv.situation != Vessel.Situations.PRELAUNCH && pv.situation != Vessel.Situations.LANDED && pv.situation != Vessel.Situations.SPLASHED)
            {
                Log.Info("revert to launch: the flight started " + pv.situation + " - no transition");
                return false;
            }
            CelestialBody b;
            try { b = FlightGlobals.Bodies[pv.orbitSnapShot.ReferenceBodyIndex]; } catch { return false; }
            double lat = pv.latitude, lon = pv.longitude, alt = pv.altitude;
            Vector3d sitePos = b.GetWorldSurfacePosition(lat, lon, alt);
            Shots.Aerial(S, sitePos, b, Math.Max(0.0, alt), out Vector3d off, out Quaternion rot, out Vector3 ray, out double tan);
            Carry(b, true, off, rot, ray, tan);
            targetId = pv.vesselID;
            switchVessel = null;
            switchVesselSize = Shots.VesselSize(v);
            titleText = string.IsNullOrEmpty(pv.vesselName) ? v.vesselName : pv.vesselName;
            detailText = Loc.T("RevertingToLaunch") + "\n" + (pv.situation == Vessel.Situations.PRELAUNCH ? SiteLabel(FlightDriver.LaunchSiteName) : ProtoSituation(pv, b)) + "\n" + SafeDate();
            framedBody = null;
            lowerThird = true;
            travelBody = b;
            travelSubject = () => b.GetWorldSurfacePosition(lat, lon, alt);
            departTarget = anchor =>
            {
                CamPose p = Shots.ReaimOnVessel(off, rot, ray, tan);
                return new CamPose(b.GetWorldSurfacePosition(lat, lon, alt) + p.Off - anchor, p.Rot, p.TanV);
            };
            Log.Info("revert to launch: " + titleText + " back to " + SiteLabel(FlightDriver.LaunchSiteName));
            BeginFromFlight(v, fc, GameScenes.FLIGHT, Kind.RevertToLaunch);
            return true;
        }

        private static string CraftName(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
                foreach (string line in System.IO.File.ReadLines(path))
                {
                    string l = line.Trim();
                    int eq = l.IndexOf('=');
                    if (eq > 0 && l.Substring(0, eq).Trim() == "ship") return l.Substring(eq + 1).Trim();
                    if (l.StartsWith("PART", StringComparison.Ordinal)) break;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Tracking Station -> Space Center: fly to the Kerbin shot with the Space Center
        /// on the visible side; after the load the camera starts there and zooms down into the
        /// Space Center view.</summary>
        private bool TryStartTrackingToKsc(GameScenes scene = GameScenes.SPACECENTER)
        {
            S = Settings.Load();
            if (!S.enabled || !(scene == GameScenes.EDITOR ? S.editorTransition : S.spaceCenterFromTrackingStation)) return false;
            PlanetariumCamera pc = PlanetariumCamera.fetch;
            CelestialBody home = FlightGlobals.GetHomeBody();
            if (pc == null || home == null || ScaledCamera.Instance == null) return false;
            Vector3d site = KscSite(home);
            Shot shot = ShotSolver.SolveFar(S, site, home, Shots.SunDir(home), CameraRig.Aspect);
            double sx = 2.0 * S.planetScreenX - 1.0;
            Carry(home, false, shot.Offset, shot.Rot, Vector3.forward, shot.TanV);
            titleText = scene == GameScenes.EDITOR ? EditorName(EditorDriver.editorFacility) : ArrivalText.BodyName(home);
            detailText = (scene == GameScenes.EDITOR ? ArrivalText.BodyName(home) : Loc.Stock("#autoLOC_6001642", "Kerbal Space Center")) + "\n" + SafeDate();
            framedBody = home;
            lowerThird = false;
            switchVessel = null;
            travelBody = home;
            travelCenter = null;
            travelSubject = () => home.position;
            departTarget = anchor =>
            {
                CamPose p = Shots.Reaim(shot, site, home, sx, shot.TanV);
                return new CamPose(site + p.Off - anchor, p.Rot, p.TanV);
            };
            var r = new PlanetariumRig(S, pc);
            Vector3d a0 = ScaledSpace.ScaledToLocalSpace(pc.transform.position);
            Log.Info("Tracking Station -> " + (scene == GameScenes.EDITOR ? titleText : "Space Center"));
            BeginCommon(r, () => a0, () => PlanetariumCamera.fetch == pc, NearestBody(a0, home), 10.0, false, scene,
                        scene == GameScenes.EDITOR ? Kind.TrackingToEditor : Kind.ToKsc);
            return true;
        }

        /// <summary>Main menu -> a save (resume or new game): the bars and "save / mode / date"
        /// come in over the menu, that frame holds while the game loads, then the Space Center
        /// opens on a Kerbin shot and zooms down into its own view.</summary>
        private bool TryStartSaveLoad()
        {
            menuViewValid = false;
            S = Settings.Load();
            if (!S.enabled || !S.saveLoadTransition) return false;
            Game g = HighLogic.CurrentGame;
            if (g == null) return false;
            string mode = ModeName(g);
            if (mode == null) return false;   // missions, scenarios, tutorials
            string name = HighLogic.SaveFolder;
            if (string.IsNullOrEmpty(name)) name = g.Title;
            if (string.IsNullOrEmpty(name)) name = "Kerbal Space Program";
            double ut = 0.0;
            try { if (g.flightState != null) ut = g.flightState.universalTime; } catch { }
            string date;
            try { date = KSPUtil.PrintDate(ut, false); } catch { date = ""; }
            titleText = name;
            var saveLines = new List<string> { mode + (string.IsNullOrEmpty(date) ? "" : "   \u00b7   " + date) };
            saveLines.AddRange(CardFacts.Save(g));
            detailText = string.Join("\n", saveLines.ToArray());
            framedBody = null;
            lowerThird = true;
            switchVessel = null;
            staticDepart = true;
            carryValid = false;
            Log.Info("loading save " + name + " (" + mode + ", " + date + ")");
            HideMenu();
            CelestialBody home = null;
            try { home = FlightGlobals.GetHomeBody(); } catch { }
            BeginCommon(new NullDriver(), () => Vector3d.zero, () => true, home, 10.0, false,
                        GameScenes.SPACECENTER, Kind.SaveLoad);
            return true;
        }

        /// <summary>
        /// A save load from the main menu that QuickStart will take on to a craft, the Tracking
        /// Station or the VAB / SPH: the card stays up at the Space Center (the view is built under
        /// it as usual) instead of dissolving into the zoom down, until QuickStart's next load,
        /// which then goes on from the same card. Without that load within a minute, or once
        /// QuickStart stops (Escape), the Space Center opens as usual.
        /// </summary>
        private bool QuickStartHolds()
        {
            if (kind != Kind.SaveLoad || qsHoldGaveUp) return false;
            if (!QuickStartCompat.Continuing(out GameScenes next))
            {
                if (qsHold) Log.Info("QuickStart went no further: the Space Center opens");
                qsHold = false;
                qsHoldGaveUp = true;
                return false;
            }
            if (kscWarmDoneAt >= 0 && t > kscWarmDoneAt + 60.0 * Speed())
            {
                Log.Warn("QuickStart's next load did not come within a minute: the Space Center opens");
                qsHold = false;
                qsHoldGaveUp = true;
                return false;
            }
            if (!qsHold) Log.Info("QuickStart goes on to the " + next + ": the card stays up at the Space Center");
            qsHold = true;
            return true;
        }

        /// <summary>QuickStart's load from the Space Center, joined onto the card that is still up:
        /// the Space Center arrival ends unseen and the load goes on from the same frozen card to
        /// the usual arrival there.</summary>
        private bool TryJoinQuickStart(GameScenes scene)
        {
            if (retStart >= 0 || overlay == null) return false;   // already zooming down: a normal load
            S = Settings.Load();
            CelestialBody home = FlightGlobals.GetHomeBody();
            if (home == null) return false;
            Kind k;
            Guid id = Guid.Empty;
            string where;
            if (scene == GameScenes.FLIGHT)
            {
                if (!S.vesselSwitchTransition) return false;
                ProtoVessel pv = null;
                try
                {
                    Game g = FlightDriver.StartupBehaviour == FlightDriver.StartupBehaviours.RESUME_SAVED_CACHE && FlightDriver.FlightStateCache != null
                             ? FlightDriver.FlightStateCache : HighLogic.CurrentGame;
                    int idx = FlightDriver.FocusVesselAfterLoad;
                    var list = g != null && g.flightState != null ? g.flightState.protoVessels : null;
                    if (list != null && idx >= 0 && idx < list.Count) pv = list[idx];
                }
                catch { }
                if (pv == null) return false;
                k = Kind.VesselSwitch;
                id = pv.vesselID;
                where = pv.vesselName;
            }
            else if (scene == GameScenes.TRACKSTATION)
            {
                if (!S.trackingStationTransition) return false;
                k = Kind.EditorToTracking;
                where = "the Tracking Station";
                PlanetariumCamera pc = PlanetariumCamera.fetch;
                if (pc != null) AimTrackingOpening(pc, KscSite(home) - home.position, "the Space Center");
            }
            else if (scene == GameScenes.EDITOR)
            {
                if (!S.editorTransition) return false;
                k = Kind.EditorSwitch;
                where = "the " + EditorName(EditorDriver.editorFacility);
            }
            else return false;

            // end the Space Center arrival without its reveal, keeping the card
            Overlay card = overlay;
            overlay = null;
            string title = titleText, detail = detailText;
            bool lower = lowerThird;
            qsHold = false;
            measuring = false;
            uiHidden = false;   // the HUD stays hidden: no show-UI event between the two
            ReleaseKsc();
            Cleanup();

            titleText = title;
            detailText = detail;
            lowerThird = lower;
            framedBody = null;
            switchVessel = null;
            staticDepart = true;
            carryValid = false;
            if (id != Guid.Empty) targetId = id;
            Log.Info("QuickStart loads " + where + ": going on from the save card");
            carriedOverlay = card;
            BeginCommon(new NullDriver(), () => Vector3d.zero, () => true, home, 10.0, false, scene, k);
            HideCanvases();   // the clean-up gave the mods' canvases back: hidden again in the same frame
            Freeze(false);   // the frame is already frozen under the card
            cardAtFreeze = new OverlayFrame { Bars = 1f, LowerThird = lowerThird, TitleAlpha = 1f, DetailAlpha = 1f, Line = 1f };
            overlay.Apply(LoadingOverlay(0));
            return true;
        }

        private static string gameLoadName;
        private static int gameLoadFrame = -100000;

        /// <summary>A save is being loaded from inside a game (quickload, a pause menu's Load).</summary>
        internal static void NoteGameLoad(string name)
        {
            gameLoadName = name;
            gameLoadFrame = Time.frameCount;
        }

        /// <summary>A save or the quicksave loaded while playing: the card ("&lt;save&gt;", "Quickload" /
        /// "Loading &lt;file&gt;", the date, the save's funds, science and reputation) comes in over the
        /// current view, then the loaded game opens - at the Space Center with the usual zoom down, or
        /// in flight with the usual arrival on its craft.</summary>
        private bool TryStartGameLoad(GameScenes scene)
        {
            S = Settings.Load();
            if (!S.enabled || !S.saveLoadTransition) return false;
            Game g = HighLogic.CurrentGame;   // already the loaded game
            if (g == null) return false;
            string mode = ModeName(g);
            if (mode == null) return false;   // missions, scenarios, tutorials
            string file = gameLoadName ?? "";
            string what = file.Equals("quicksave", StringComparison.OrdinalIgnoreCase) ? Loc.T("Quickload")
                        : file.Equals("persistent", StringComparison.OrdinalIgnoreCase) || file.Length == 0 ? Loc.T("LoadingTheSave")
                        : Loc.T("LoadingFile", file);
            string name = HighLogic.SaveFolder;
            if (string.IsNullOrEmpty(name)) name = g.Title;
            if (string.IsNullOrEmpty(name)) name = "Kerbal Space Program";
            double ut = 0.0;
            try { if (g.flightState != null) ut = g.flightState.universalTime; } catch { }
            string date;
            try { date = KSPUtil.PrintDate(ut, false); } catch { date = ""; }
            var lines = new List<string> { what + "   \u00b7   " + mode + (string.IsNullOrEmpty(date) ? "" : "   \u00b7   " + date) };
            Kind k = Kind.SaveLoad;
            if (scene == GameScenes.FLIGHT)
            {
                // the craft it opens on (as the VAB / SPH -> craft flow)
                ProtoVessel pv = null;
                try
                {
                    Game fg = FlightDriver.StartupBehaviour == FlightDriver.StartupBehaviours.RESUME_SAVED_CACHE && FlightDriver.FlightStateCache != null
                              ? FlightDriver.FlightStateCache : g;
                    int idx = FlightDriver.FocusVesselAfterLoad;
                    var list = fg != null && fg.flightState != null ? fg.flightState.protoVessels : null;
                    if (list != null && idx >= 0 && idx < list.Count) pv = list[idx];
                }
                catch { }
                if (pv == null) return false;
                CelestialBody b = null;
                try { b = FlightGlobals.Bodies[pv.orbitSnapShot.ReferenceBodyIndex]; } catch { }
                targetId = pv.vesselID;
                lines.Add((string.IsNullOrEmpty(pv.vesselName) ? Loc.T("Vessel") : pv.vesselName) + "   \u00b7   " + ProtoSituation(pv, b));
                k = Kind.VesselSwitch;
            }
            else lines.AddRange(CardFacts.Save(g));
            titleText = name;
            detailText = string.Join("\n", lines.ToArray());
            framedBody = null;
            lowerThird = true;
            switchVessel = null;
            staticDepart = true;
            carryValid = false;
            menuViewValid = false;
            Log.Info("loading " + (file.Length > 0 ? "'" + file + "'" : "a save") + " from " + HighLogic.LoadedScene + " into " + scene
                     + " (" + name + ", " + mode + ", " + date + ")");
            CelestialBody home = null;
            try { home = FlightGlobals.GetHomeBody(); } catch { }
            BeginCommon(new NullDriver(), () => Vector3d.zero, () => true, home, 10.0, false, scene, k);
            return true;
        }

        private struct FacadeShot
        {
            public PSystemSetup.SpaceCenterFacility Fac;
            public Vector3d End, Look, Mid;
            public Quaternion Rot;
            public double Tan;
            public string Describe;
        }

        // The building's oriented box, captured at plan time (FacadePose): a short no-rise
        // flight to the facade can still arc into a crane or a corner - the path is pushed out
        // of it (a handful of metres of margin).
        private bool facadeBoxValid;
        private Vector3d facadeBoxCentre;
        private Vector3 facadeBoxExtents;
        private Quaternion facadeBoxRot;

        /// <summary>Pushes a point out of an oriented box with a margin on every axis (if inside it).
        /// The box is given in world coordinates (centre, extents, rotation).</summary>
        private static Vector3d OutsideBox(Vector3d p, Vector3d centre, Vector3 extents, Quaternion rot, double margin)
        {
            Vector3d rel = p - centre;
            Vector3 loc = Quaternion.Inverse(rot) * (Vector3)rel;
            Vector3 ext = extents + Vector3.one * (float)margin;
            if (Mathf.Abs(loc.x) > ext.x || Mathf.Abs(loc.y) > ext.y || Mathf.Abs(loc.z) > ext.z) return p;
            float px = ext.x - Mathf.Abs(loc.x);
            float py = ext.y - Mathf.Abs(loc.y);
            float pz = ext.z - Mathf.Abs(loc.z);
            Vector3 push;
            if (px <= py && px <= pz) push = Vector3.right * (loc.x >= 0f ? 1f : -1f) * px;
            else if (py <= pz) push = Vector3.up * (loc.y >= 0f ? 1f : -1f) * py;
            else push = Vector3.forward * (loc.z >= 0f ? 1f : -1f) * pz;
            return centre + (Vector3d)(rot * (loc + push));
        }

        /// <summary>
        /// The view of the VAB / SPH from outside: in front of the side facing its launch site (the
        /// VAB's doors toward the pad, the SPH's toward the runway; the camera's side when that site
        /// is not found), far enough back that the whole building is in frame (its visible height
        /// ~75 % of the view), a little above the ground, looking at the facade's middle. Where the
        /// flight into the building ends, and where leaving it starts.
        /// </summary>
        private bool FacadePose(EditorFacility f, CelestialBody home, Vector3d camPos, out FacadeShot fs)
        {
            fs = new FacadeShot();
            var fac = Facility(f == EditorFacility.SPH ? "SpaceplaneHangar" : "VehicleAssemblyBuilding");
            if (fac == null || fac.facilityTransform == null) return false;
            if (!BuildingBox(fac.facilityTransform, out Vector3d bc, out Vector3 ext, out Quaternion brot, out string boxHow)) return false;
            facadeBoxValid = true; facadeBoxCentre = bc; facadeBoxExtents = ext; facadeBoxRot = brot;
            Vector3d up = (bc - home.position).normalized;
            string sideFrom = f == EditorFacility.SPH ? "the runway" : "the launch pad";
            var site = Facility(f == EditorFacility.SPH ? "Runway" : "LaunchPad");
            Vector3d hc = site != null && site.facilityTransform != null ? (Vector3d)site.facilityTransform.position - bc : camPos - bc;
            if (site == null || site.facilityTransform == null) sideFrom = "the camera";
            hc = hc - up * Vector3d.Dot(hc, up);
            hc = hc.sqrMagnitude > 1.0 ? hc.normalized : ShotSolver.Perp(up);
            double support = Support(ext, brot, hc), halfH = Support(ext, brot, up);
            // heights from the real ground in front of the facade: the building's box reaches below
            // the ground (foundations), so its bottom is no reference
            Vector3d e0 = bc + hc * (support + 6.0);
            double gE = BaseGround(home, e0, bc);
            double vis = Math.Max(10.0, Math.Min((bc - home.position).magnitude + halfH - gE, 2.0 * halfH));
            double back = Clamp(1.35 * vis, 40.0, 400.0);
            Vector3d e1 = bc + hc * (support + back);
            double g1 = Math.Max(GroundRadius(home, e1, true), gE - 5.0);
            fs.End = home.position + (e1 - home.position).normalized * (g1 + Clamp(0.3 * vis, 12.0, 60.0));
            Vector3d face = bc + hc * support;
            fs.Look = home.position + (face - home.position).normalized * (gE + 0.45 * vis);
            fs.Mid = home.position + (bc - home.position).normalized * (gE + 0.45 * vis);
            fs.Tan = Math.Tan(S.cameraFov * 0.5 * Math.PI / 180.0);
            fs.Rot = ShotSolver.AimAnyRay(fs.Look - fs.End, new Vector3d(0, 0, 1), up);
            fs.Fac = fac;
            fs.Describe = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "ground {0:F0} m, building {1:F0} m high, {2:F0} m across, from {3}; view {4:F0} m in front of the side facing {5}, {6:F0} m above the ground, looking at {7:F0} m",
                gE - home.Radius, vis, 2.0 * support, boxHow, back, sideFrom, (fs.End - home.position).magnitude - g1, 0.45 * vis);
            return true;
        }

        private EditorFacility exitFacility;

        /// <summary>VAB / SPH -> Space Center: the card comes in over the editor and that frame holds
        /// while the game loads and settles; then the Space Center opens just outside the building
        /// (the view the flight into it ends on) and the camera flies back to the Space Center's
        /// own view - no trip to orbit.</summary>
        private bool TryStartEditorExit()
        {
            S = Settings.Load();
            if (!S.enabled || !S.editorExitTransition) return false;
            CelestialBody home = null;
            try { home = FlightGlobals.GetHomeBody(); } catch { }
            if (home == null) return false;
            titleText = Loc.Stock("#autoLOC_6001642", "Kerbal Space Center");
            detailText = ArrivalText.BodyName(home) + "\n" + SafeDate();
            framedBody = null;
            lowerThird = true;
            switchVessel = null;
            staticDepart = true;
            carryValid = false;
            exitFacility = EditorDriver.editorFacility;
            Log.Info("leaving the " + (exitFacility == EditorFacility.SPH ? "SPH" : "VAB") + " for the Space Center");
            BeginCommon(new NullDriver(), () => Vector3d.zero, () => true, home, 10.0, false,
                        GameScenes.SPACECENTER, Kind.EditorExit);
            return true;
        }

        /// <summary>Flight -> VAB / SPH ("Revert to VAB / SPH", or another mod's button such as
        /// QuickGoTo's): near the Space Center the camera flies from the craft to the building's
        /// facade, as from the Space Center; from further away (its buildings not built in the
        /// flight scene) to the home planet's shot with the Space Center in view. The card holds
        /// while the editor loads, then dissolves into it.</summary>
        private void BeginFlightToEditor(Vessel v, FlightCamera fc)
        {
            CelestialBody home = FlightGlobals.GetHomeBody();
            EditorFacility f = EditorDriver.editorFacility;
            bool sph = f == EditorFacility.SPH;
            bool revert = Time.frameCount - revertFrame < 10;
            string fallback = sph ? Loc.Stock("#autoLOC_6001661", "Spaceplane Hangar") : Loc.Stock("#autoLOC_6001660", "Vehicle Assembly Building");
            framedBody = null;
            lowerThird = true;
            switchVessel = null;
            carryValid = false;
            travelBody = home;
            Vector3d camPos = (Vector3d)fc.transform.position;
            FacadeShot fs = new FacadeShot();
            bool near = NearKsc(v, home, KscSite(home), out double km) && FacadePose(f, home, camPos, out fs);
            titleText = near ? FacilityName(fs.Fac, fallback) : fallback;
            detailText = (revert ? Loc.T("Reverting", v.vesselName) + "\n" : "") + SafeDate();
            if (near)
            {
                Vector3d mid = fs.Mid, look = fs.Look, end = fs.End;
                Quaternion endRot = fs.Rot;
                double tan0 = fs.Tan;
                noRise = (end - camPos).magnitude < 10000.0;
                travelCenter = () => mid;
                travelSubject = () => look;
                departTarget = anchor => new CamPose(end - anchor, endRot, tan0);
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "{0} -> {1}{2} ({3}; {4:F1} km from the camera)", v.vesselName, titleText, revert ? " (revert)" : "",
                    fs.Describe, (end - camPos).magnitude / 1000.0));
            }
            else
            {
                // the planet shot with the Space Center on the visible side (as for flight -> Space Center)
                double sx = 2.0 * S.planetScreenX - 1.0;
                Vector3d site = KscSite(home);
                Shot ks = ShotSolver.SolveFar(S, site, home, Shots.SunDir(home), CameraRig.Aspect);
                framedBody = home;
                lowerThird = false;
                departTarget = anchor =>
                {
                    Vector3d st = KscSite(home);
                    CamPose p = Shots.Reaim(ks, st, home, sx, ks.TanV);
                    return new CamPose(st + p.Off - anchor, p.Rot, p.TanV);
                };
                travelSubject = () => home.position;
                Log.Info(v.vesselName + " -> " + titleText + (revert ? " (revert)" : "") + ": flying to " + home.bodyName
                         + (km >= 0 ? string.Format(System.Globalization.CultureInfo.InvariantCulture, " ({0:F0} km from the Space Center)", km) : ""));
            }
            BeginFromFlight(v, fc, GameScenes.EDITOR, Kind.FlightToEditor);
        }

        /// <summary>A craft on the home planet close to the Space Center and low: within 100 km of
        /// it and below 30 km (the pad, the runway, a landing nearby, a short flight).</summary>
        private static bool NearKsc(Vessel v, CelestialBody home, Vector3d site, out double km)
        {
            km = -1;
            try
            {
                if (v == null || home == null || v.mainBody != home) return false;
                km = (v.GetWorldPos3D() - site).magnitude / 1000.0;
                return km < 100.0 && v.altitude < 30000.0;
            }
            catch { return false; }
        }

        /// <summary>The Space Center's surface point (remembered from the Space Center scene;
        /// the stock site until then).</summary>
        private static Vector3d KscSite(CelestialBody home)
        {
            RememberKsc();
            bool known = !double.IsNaN(kscLat);
            return home.GetWorldSurfacePosition(known ? kscLat : -0.0972, known ? kscLon : -74.5577, 0.0);
        }

        private static void RememberKsc()
        {
            try
            {
                SpaceCenter sc = SpaceCenter.Instance;
                if (sc != null && (sc.Latitude != 0.0 || sc.Longitude != 0.0)) { kscLat = sc.Latitude; kscLon = sc.Longitude; }
            }
            catch { }
        }

        private static double Clamp(double v, double lo, double hi) { return v < lo ? lo : (v > hi ? hi : v); }

        /// <summary>
        /// Radius (from the planet's centre) of what is below a point: with buildings = a ray down
        /// against the local scenery (terrain and buildings); otherwise, or when the ray finds
        /// nothing, the terrain height of the planet's surface definition; never under the sea.
        /// Lives in TerrainFloor (shared with the arrival shot); the private forwarder keeps the
        /// call sites unchanged.
        /// </summary>
        private static double GroundRadius(CelestialBody b, Vector3d p, bool withBuildings) => TerrainFloor.GroundRadius(b, p, withBuildings);

        /// <summary>The ground beside a Space Center building: the ground found there, but never
        /// below the terrain under the building itself (a miss or the sea read off its edge).</summary>
        private static double BaseGround(CelestialBody b, Vector3d p, Vector3d building)
        {
            double g = GroundRadius(b, p, true);
            double under = GroundRadius(b, building, false);
            return under > b.Radius + 1.0 && g < under - 15.0 ? under : g;
        }

        /// <summary>
        /// Keeps a camera above the terrain + margin with a soft floor: well above it nothing
        /// changes, near it the camera eases up smoothly (a hard clamp shows as a sudden flat
        /// glide along the ground). Lives in TerrainFloor; the private forwarder keeps the call
        /// sites unchanged.
        /// </summary>
        private static Vector3d SoftGround(CelestialBody b, Vector3d cam, double margin, double k) => TerrainFloor.SoftGround(b, cam, margin, k);

        private static string SiteLabel(string site)
        {
            if (string.IsNullOrEmpty(site) || site == "LaunchPad") return Loc.T("LaunchPad");
            if (site == "Runway") return Loc.Stock("#autoLOC_6001662", "Runway");
            return site;
        }

        private static PSystemSetup.SpaceCenterFacility Facility(string name)
        {
            try { return PSystemSetup.Instance != null ? PSystemSetup.Instance.GetSpaceCenterFacility(name) : null; }
            catch { return null; }
        }

        private static string FacilityName(PSystemSetup.SpaceCenterFacility fac, string fallback)
        {
            try
            {
                string n = fac.facilityDisplayName;
                if (!string.IsNullOrEmpty(n)) n = KSP.Localization.Localizer.Format(n);
                if (!string.IsNullOrEmpty(n) && !n.StartsWith("#")) return n;
            }
            catch { }
            return fallback;
        }

        /// <summary>A building's box in its own frame (renderer bounds), centre in world space.</summary>
        private static bool BuildingBox(Transform bt, out Vector3d centre, out Vector3 extents, out Quaternion rot)
        {
            return BuildingBox(bt, out centre, out extents, out rot, out _);
        }

        /// <summary>
        /// The building's box in its own frame, from its solid colliders (the physical building),
        /// else from plain mesh renderers. Each collider counts with its own oriented box (box
        /// collider size, mesh collider mesh bounds), not its world-axis bounds: KSP's world axes
        /// are tilted at the Space Center, and the world box of a wide flat slab is tall - the SPH
        /// measured 259 m high and its ground was read far out on the coast. The ground slabs and
        /// aprons around a building (flat boxes, under 8 m high) are left out when it has others.
        /// </summary>
        private static bool BuildingBox(Transform bt, out Vector3d centre, out Vector3 extents, out Quaternion rot, out string how)
        {
            centre = Vector3d.zero; extents = Vector3.zero; rot = bt.rotation; how = "none";
            CelestialBody home = FlightGlobals.GetHomeBody();
            Vector3 upW = home != null ? ((Vector3)((Vector3d)bt.position - home.position)).normalized : bt.up;
            var boxes = new System.Collections.Generic.List<OwnBox>();
            var slabs = new System.Collections.Generic.List<OwnBox>();
            foreach (Collider c in bt.GetComponentsInChildren<Collider>(false))
            {
                if (c == null || !c.enabled || c.isTrigger) continue;
                OwnBox b = ColliderBox(c);
                if (b.Height(upW) < 8f) slabs.Add(b);
                else boxes.Add(b);
            }
            string src = "colliders";
            if (boxes.Count == 0 && slabs.Count > 0) { boxes = slabs; src = "flat colliders"; }
            else if (slabs.Count > 0) src = "colliders, " + slabs.Count + " flat ones left out";
            if (boxes.Count == 0)
            {
                src = "meshes";
                foreach (Renderer r in bt.GetComponentsInChildren<Renderer>(false))
                {
                    if (!(r is MeshRenderer) || !r.enabled) continue;
                    MeshFilter mf = r.GetComponent<MeshFilter>();
                    if (mf != null && mf.sharedMesh != null) boxes.Add(new OwnBox(r.name, r.transform, mf.sharedMesh.bounds));
                    else boxes.Add(new OwnBox(r.name, null, r.bounds));
                }
            }
            Quaternion inv = Quaternion.Inverse(rot);
            bool any = false;
            Bounds local = new Bounds();
            string top = "";
            float topY = float.NegativeInfinity;
            Vector3 upL = inv * upW;
            foreach (OwnBox ob in boxes)
            {
                for (int i = 0; i < 8; i++)
                {
                    Vector3 l = inv * (ob.Corner(i) - bt.position);
                    if (!any) { local = new Bounds(l, Vector3.zero); any = true; }
                    else local.Encapsulate(l);
                    float hy = Vector3.Dot(l, upL);
                    if (hy > topY) { topY = hy; top = ob.Name; }
                }
            }
            if (!any || local.extents.magnitude > 2000f || local.extents.magnitude < 1f) return false;
            centre = (Vector3d)(bt.position + rot * local.center);
            extents = local.extents;
            how = src + " (" + boxes.Count + ", top: " + top + ")";
            return true;
        }

        private struct OwnBox
        {
            public string Name; public Transform T; public Bounds B;   // B in T's frame (world when T is null)
            public OwnBox(string n, Transform t, Bounds b) { Name = n; T = t; B = b; }

            public Vector3 Corner(int i)
            {
                Vector3 lc = B.center + Vector3.Scale(B.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                return T != null ? T.TransformPoint(lc) : lc;
            }

            /// <summary>The box's height along a world direction.</summary>
            public float Height(Vector3 up)
            {
                float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
                for (int i = 0; i < 8; i++) { float h = Vector3.Dot(Corner(i), up); lo = Mathf.Min(lo, h); hi = Mathf.Max(hi, h); }
                return hi - lo;
            }
        }

        private static OwnBox ColliderBox(Collider c)
        {
            try
            {
                if (c is BoxCollider bx) return new OwnBox(c.name, c.transform, new Bounds(bx.center, bx.size));
                if (c is MeshCollider mc && mc.sharedMesh != null) return new OwnBox(c.name, c.transform, mc.sharedMesh.bounds);
                if (c is SphereCollider sp) return new OwnBox(c.name, c.transform, new Bounds(sp.center, Vector3.one * (2f * sp.radius)));
            }
            catch { }
            return new OwnBox(c.name, null, c.bounds);
        }

        /// <summary>Half-width of a box (own frame) along a world direction.</summary>
        private static double Support(Vector3 ext, Quaternion rot, Vector3d dir)
        {
            Vector3 d = Quaternion.Inverse(rot) * (Vector3)dir.normalized;
            return Math.Abs(ext.x * d.x) + Math.Abs(ext.y * d.y) + Math.Abs(ext.z * d.z);
        }

        /// <summary>The launch's opening shot: just outside the VAB / SPH entrance, facing the craft.</summary>
        private bool DoorPose(Vessel v, Vector3d anchor, out Vector3d off, out Quaternion rot, out Vector3 ray, out double tanV)
        {
            off = Vector3d.zero; rot = Quaternion.identity; ray = Vector3.forward;
            tanV = Math.Tan(S.cameraFov * 0.5 * Math.PI / 180.0);
            var fac = Facility(launchFacility == EditorFacility.SPH ? "SpaceplaneHangar" : "VehicleAssemblyBuilding");
            if (fac == null || fac.facilityTransform == null) return false;
            if (!BuildingBox(fac.facilityTransform, out Vector3d bc, out Vector3 ext, out Quaternion brot)) return false;
            Vector3d up = (bc - v.mainBody.position).normalized;
            Vector3d toV = anchor - bc;
            Vector3d h = toV - up * Vector3d.Dot(toV, up);
            if (h.sqrMagnitude < 1.0) return false;
            h = h.normalized;
            double support = Support(ext, brot, h), halfH = Support(ext, brot, up);
            // the height from the real ground outside the entrance (the mesh box reaches below it)
            Vector3d d0 = bc + h * (support + 12.0);
            CelestialBody b = v.mainBody;
            double gD = BaseGround(b, d0, bc);
            double vis = Math.Max(10.0, Math.Min((bc - b.position).magnitude + halfH - gD, 2.0 * halfH));
            double lift = Clamp(0.15 * vis, 5.0, 15.0);
            // the SPH's craft is far down the runway, past the buildings and the ground between:
            // its shot starts well up, looking down the runway
            if (launchFacility == EditorFacility.SPH)
            {
                Vector3d flat = anchor - d0;
                flat = flat - up * Vector3d.Dot(flat, up);
                lift = Math.Max(lift, Clamp(0.2 * flat.magnitude, 60.0, 200.0));
            }
            Vector3d door = b.position + (d0 - b.position).normalized * (gD + lift);
            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "launch shot: entrance ground {0:F0} m, camera {1:F0} m above it, {2:F0} m from the craft ({3})",
                gD - b.Radius, (door - b.position).magnitude - gD, (door - anchor).magnitude, launchFacility));
            if ((door - anchor).magnitude < 50.0) return false;
            if ((door - anchor).magnitude > 5000.0) return false;   // another launch site: the aerial shot instead
            off = door - anchor;
            ray = (Vector3)ShotSolver.Ray(0.0, -0.05, tanV, CameraRig.Aspect);
            rot = ShotSolver.AimAnyRay(anchor - door, (Vector3d)ray, up);
            return true;
        }

        /// <summary>The editor's last view (its pose against the backdrop's pad, forward = from the pad
        /// towards the building) on the real pad: the craft's lowest point stands for the deck,
        /// forward from it towards the VAB.</summary>
        private bool LaunchCarryPose(Vessel v, Vector3d anchor, out CamPose pose)
        {
            pose = default(CamPose);
            launchCarry = false;
            try
            {
                if (launchFacility == EditorFacility.SPH) return false;
                var fac = Facility("VehicleAssemblyBuilding");
                if (fac == null || fac.facilityTransform == null) return false;
                if (!BuildingBox(fac.facilityTransform, out Vector3d bc, out Vector3 ext, out Quaternion brot)) return false;
                CelestialBody b = v.mainBody;
                Vector3d up = (anchor - b.position).normalized;
                Vector3d fw = bc - anchor;
                fw -= up * Vector3d.Dot(fw, up);
                if (fw.sqrMagnitude < 100.0 || fw.magnitude > 5000.0) return false;   // another launch site
                double low = 0.0;
                foreach (Part pt in v.parts)
                    if (pt != null) low = Math.Min(low, Vector3d.Dot((Vector3d)pt.transform.position - anchor, up));
                Vector3d deck = anchor + up * (low - 1.0);
                Quaternion F = Quaternion.LookRotation((Vector3)fw.normalized, (Vector3)up);
                Vector3d cam = deck + (Vector3d)(F * launchRelPos);
                pose = new CamPose(cam - anchor, F * launchRelRot, launchTan);
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "launch shot: the editor's last view of the pad, {0:F0} m from the craft", (cam - anchor).magnitude));
                return true;
            }
            catch (Exception e) { Log.Warn("launch shot from the editor's view: " + e.Message); return false; }
        }

        private static CelestialBody NearestBody(Vector3d p, CelestialBody fallback)
        {
            CelestialBody best = fallback;
            double bestD = double.MaxValue;
            foreach (CelestialBody b in FlightGlobals.Bodies)
            {
                if (b == null) continue;
                double d = (b.position - p).magnitude - b.Radius;
                if (d < bestD) { bestD = d; best = b; }
            }
            return best;
        }

        // ------------------------------------------------------------------ starting

        /// <summary>Flight scene departure: the camera rig around the departing craft.</summary>
        private void BeginFromFlight(Vessel v, FlightCamera fc, GameScenes scene, Kind k)
        {
            var r = new CameraRig(S, fc);
            departVessel = v;
            BeginCommon(r, () => r.Anchor(v), () => departVessel != null && FlightCamera.fetch == fc,
                        v.mainBody, Shots.VesselSize(v), true, scene, k);
        }

        private void BeginCommon(ICamDriver driver, Func<Vector3d> anchorFn, Func<bool> alive, CelestialBody fromBody,
                                 double size, bool fromFlight, GameScenes scene, Kind k)
        {
            kind = k;
            targetScene = scene;
            departBody = fromBody;
            departAnchor = anchorFn;
            departAlive = alive;
            departFromFlight = fromFlight;
            t = 0;
            loadIssued = sceneArrived = false;
            targetLoaded = awaitReload = false;
            settle = 0;
            clickAt = Time.realtimeSinceStartup;
            measuring = false;
            usableFrames = 0;
            stallFrames = 0;
            maxStall = 0f;
            liveAt = -1;
            waitUnpack = unpackLogged = false;
            retStart = -1;
            riseRequired = false;
            facadeBoxValid = false;
            preloaded = cardSkipped = holdCut = false;
            cardEndAt = -1f;
            directFlight = directArrive = false;
            directSwitchU = 1.0;
            departApplied = false;
            probeStarted = false;
            preloadTried = false;
            frameN = 0;
            frameHasPrev = false;
            groundWaitFrom = -1;
            retFromFrameSet = false;
            rehideUi = false;
            if (scaledFixBroken) { scaledFixBroken = false; scaledFixApartRun = 0; }   // one bad case must not switch it off for the session
            if (!scaledFixHooked) { Camera.onPreCull += ScaledFixPreCull; scaledFixHooked = true; }   // before the probe, which reads its result
            if (S.frameProbe && !probeHooked) { Camera.onPreCull += ProbePreCull; probeHooked = true; }
            probeLeft = 0;
            turnW = 1.0;
            turnFix = Quaternion.identity;
            Director.AbortActive("scene transition");

            drv = driver;
            drv.TakenAway = () => { if (phase == Phase.Depart) t = 1e9; };   // jump straight to the capture
            Vector3d anchor0 = anchorFn();
            departStart = drv.Current(anchor0);
            flightLam = null;
            if (staticDepart) { turnSeconds = 0.0; travelSeconds = Math.Max(S.launchHoldSeconds, doorLook ? S.launchDoorSeconds : 0.0); }
            else if (pullBack)
            {
                // from the camera's distance to what it looks at out to ~1 million km (further when
                // the nearest body is far: it ends a speck)
                turnSeconds = 0.0;
                travelSeconds = PullSeconds;
                Vector3d c0 = anchor0 + departStart.Off;
                double rc = double.MaxValue;
                try { foreach (CelestialBody b in FlightGlobals.Bodies) if (b != null) rc = Math.Min(rc, (c0 - b.position).magnitude); } catch { }
                if (rc == double.MaxValue) rc = 1e7;
                pullFrom = Math.Max(5.0, departStart.Off.magnitude);
                pullTo = Math.Max(1e9, 60.0 * rc);
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "pulling back {0:F0} m -> {1:F0} km over {2:F1} s", pullFrom, pullTo / 1000.0, PullSeconds));
            }
            else PlanFlight(size, anchor0);

            InputLockManager.SetControlLock(ControlTypes.All, LockId);
            HideHud();
            if (fromFlight)
            {
                if (MapView.MapIsEnabled) MapView.ExitMapView();
                try
                {
                    if (CameraManager.Instance != null && CameraManager.Instance.currentCameraMode != CameraManager.CameraMode.Flight)
                        CameraManager.Instance.SetCameraFlight();
                }
                catch { }
            }
            HoldVessels();
            drv.Take();
            // the main menu has no game time (and keeps its animation); launches have nothing in
            // motion to hold (the editor has no physics) - and the music plays on until the switch
            if (k != Kind.SaveLoad && k != Kind.Launch && k != Kind.EditorExit) FreezeTime();
            musicWasPlaying = MusicPlaying();
            musicLogged = false;
            overlay = carriedOverlay ?? new Overlay(S, titleText, detailText, kind == Kind.VesselSwitch || kind == Kind.RevertToLaunch ? titleText : "", true);
            carriedOverlay = null;
            frozenZoom = 1f;
            frozenPlanetOnScreen = false;
            turn.Reset();
            phase = Phase.Depart;
            // Parallax keeps no far-model textures loaded in the Space Center: the bodies this move
            // flies to or over, loaded before the preload holds Unity's load queue
            if (HighLogic.LoadedScene == GameScenes.SPACECENTER && !staticDepart)
            {
                var show = new List<CelestialBody>(ParallaxScaled.WithParents(fromBody));
                show.AddRange(ParallaxScaled.WithParents(travelBody));
                ParallaxScaled.EnsureLoaded(show, "the departure from the Space Center");
            }
            preloaded = S.preloadScene && !inSceneSwitch && ScenePreload.Start(scene);
            if (preloaded && S.dynamicTiming)
            {
                try { PlanLoadTiming(); }
                catch (Exception e) { Log.Warn("dynamic timing: " + e.Message); }
            }
        }

        /// <summary>
        /// The card shows for whatever of the background read is left when the camera move ends,
        /// plus everything after the switch (the old scene is gone then: no camera move can hide
        /// that part). So the move is lengthened only while the read is still running, to leave
        /// about cardTargetSeconds of card, and never past dynamicMaxSeconds; the card is left out
        /// when the load is expected to be over within cardSkipSeconds of the switch.
        /// </summary>
        private void PlanLoadTiming()
        {
            if (!LoadTimes.Expected(LoadKey, out float read, out float after))
            {
                Log.Info("dynamic timing: no load times recorded for " + LoadKey + " yet");
                return;
            }
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            // read / after / the targets are real seconds; the flight's are clock seconds
            double sp = Speed();
            double T0 = Math.Max(0.1, turnSeconds + travelSeconds);
            double R0 = T0 / sp;
            double want = read + after - S.cardTargetSeconds;
            double T = sp * Math.Max(R0, Math.Min(want, Math.Min(read, Math.Max(R0, S.dynamicMaxSeconds))));
            string how;
            if (T > T0 + 0.05)
            {
                double k = T / T0;
                turnSeconds *= k;
                travelSeconds *= k;
                flightT = T;
                how = string.Format(inv, "{0} lengthened {1:F1} -> {2:F1} s", staticDepart ? "hold" : "flight", T0, T);
            }
            else how = string.Format(inv, "{0} kept at {1:F1} s", staticDepart ? "hold" : "flight", T0);
            double card = Math.Max(0.0, read - T) + after;
            // A load that ends on a craft keeps its card: the planet shot with the craft's name and
            // details is the arrival's opening shot, not a wait.
            cardSkipped = S.cardSkipSeconds > 0f && card <= S.cardSkipSeconds && !staticDepart && kind != Kind.SaveLoad
                          && targetScene != GameScenes.FLIGHT;
            if (cardSkipped) overlay.TextScale = 0f;
            Log.Info(string.Format(inv, "dynamic timing ({0}; recorded {1}): {2}, card expected {3:F1} s{4}",
                LoadKey, LoadTimes.Describe(LoadKey), how, card, cardSkipped ? " - left out" : ""));
        }

        /// <summary>Per frame after the switch: a left-out card comes back if the load runs long
        /// after all; the end of the card (the frozen frame starting to dissolve) records the load.</summary>
        private void WatchCard()
        {
            if (overlay == null || !loadIssued || cardEndAt >= 0f) return;
            float now = Time.realtimeSinceStartup;
            if (phase == Phase.Loading || overlay.LastFrozenAlpha >= 0.999f)
            {
                if (Input.GetKeyDown(S.skipKey) || Input.GetKeyDown(KeyCode.Escape) || Input.GetMouseButtonDown(0)) holdCut = true;
                if (cardSkipped && now - loadAt > S.cardSkipSeconds + 0.5f)
                {
                    if (overlay.TextScale <= 0f) Log.Info("dynamic timing: the load runs longer than expected - showing the card");
                    overlay.TextScale = Mathf.Min(1f, overlay.TextScale + Time.unscaledDeltaTime / 0.8f);
                }
                return;
            }
            cardEndAt = now;
            if (!preloaded) return;
            float hold = cardEndAt - loadAt;
            if (holdCut || ScenePreload.LastRead < 0f)
            {
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "card up {0:F1} s after the switch (not recorded: {1})", hold, holdCut ? "cut short" : "read time unknown"));
                return;
            }
            float after = Math.Max(0f, hold - ScenePreload.LastReadAfterSwitch);
            LoadTimes.Record(LoadKey, ScenePreload.LastRead, after);
            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "load recorded for {0}: read {1:F1} s ({2:F1} s of it after the switch), card up {3:F1} s after the switch",
                LoadKey, ScenePreload.LastRead, ScenePreload.LastReadAfterSwitch, hold));
        }

        /// <summary>A scene load that skips the transition hook.</summary>
        internal static void LoadDirect(GameScenes scene)
        {
            bypass = true;
            HighLogic.LoadScene(scene);
        }

        /// <summary>Flight -> Space Center / Tracking Station: fly to the home planet's shot.</summary>
        private void BeginBase(Vessel v, FlightCamera fc, GameScenes scene, string place)
        {
            CelestialBody body = FlightGlobals.GetHomeBody();
            titleText = ArrivalText.BodyName(body);
            detailText = (scene == GameScenes.SPACECENTER ? Loc.Stock("#autoLOC_6001642", "Kerbal Space Center") : Loc.Stock("#autoLOC_148274", "Tracking Station")) + "\n" + SafeDate();
            framedBody = body;
            lowerThird = false;

            double sx = 2.0 * S.planetScreenX - 1.0;
            bool recovery = recovering == v && Time.frameCount - recoveringFrame < 10;
            if (scene == GameScenes.SPACECENTER && NearKsc(v, body, KscSite(body), out double kscKm))
            {
                // Near the Space Center (a recovery from the pad or runway, a craft landed close
                // by): a short flight to an aerial view of the Space Center, which the scene then
                // opens on and zooms down from - the trip out to the planet shot and back was
                // the wrong shape, and Kerbin's far model is not loaded while a craft sits on it.
                Vector3d site = KscSite(body);
                Shots.Aerial(S, site, body, 0.0, out Vector3d aOff, out Quaternion aRot, out Vector3 aRay, out double aTan);
                Carry(body, true, aOff, aRot, aRay, aTan);
                titleText = Loc.Stock("#autoLOC_6001642", "Kerbal Space Center");
                detailText = (recovery ? Loc.T("Recovering", v.vesselName) + "\n" : "") + ArrivalText.BodyName(body) + "\n" + SafeDate();
                framedBody = null;
                lowerThird = true;
                departTarget = anchor =>
                {
                    Vector3d st = KscSite(body);
                    CamPose p = Shots.ReaimOnVessel(aOff, aRot, aRay, aTan);
                    return new CamPose(st + p.Off - anchor, p.Rot, p.TanV);
                };
                travelBody = body;
                travelSubject = () => KscSite(body);
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "to the {0}: {1} {2:F0} km from it - flying to an aerial view of it ({3:F0} km up)",
                    place, recovery ? "recovering " + v.vesselName + "," : v.vesselName + " is", kscKm, Vector3d.Dot(aOff, (site - body.position).normalized) / 1000.0));
                BeginFromFlight(v, fc, scene, Kind.SpaceCenter);
                return;
            }
            if (recovery) detailText = Loc.T("Recovering", v.vesselName) + "\n" + detailText;
            if (scene == GameScenes.SPACECENTER)
            {
                // the shot the Space Center scene opens on (carried across the load), with the
                // Space Center on the visible side, so the arrival can zoom down into it
                Vector3d site = KscSite(body);
                Shot ks = ShotSolver.SolveFar(S, site, body, Shots.SunDir(body), CameraRig.Aspect);
                Carry(body, false, ks.Offset, ks.Rot, Vector3.forward, ks.TanV);
                departTarget = anchor =>
                {
                    Vector3d st = KscSite(body);   // live: the frame and the planet move during the flight
                    CamPose p = Shots.Reaim(ks, st, body, sx, ks.TanV);
                    return new CamPose(st + p.Off - anchor, p.Rot, p.TanV);
                };
            }
            else
            {
                carryValid = false;
                Vector3d a0 = (Vector3d)fc.GetPivot().position;
                Shot shot = ShotSolver.SolveFar(S, a0, body, Shots.SunDir(body), CameraRig.Aspect);
                departTarget = anchor => Shots.Reaim(shot, anchor, body, sx, shot.TanV);
                // the Tracking Station then opens on the side of the planet the frozen shot shows
                if (scene == GameScenes.TRACKSTATION && PlanetariumCamera.fetch != null)
                {
                    CamPose e0 = departTarget(a0);
                    AimTrackingOpening(PlanetariumCamera.fetch, a0 + e0.Off - body.position, "the side of the planet shot");
                }
            }
            travelBody = body;
            travelSubject = () => body.position;
            double farKm = -1;
            if (scene == GameScenes.SPACECENTER) NearKsc(v, body, KscSite(body), out farKm);
            Log.Info("to the " + place + ": flying to " + body.bodyName
                     + (farKm >= 0 ? string.Format(System.Globalization.CultureInfo.InvariantCulture,
                         " ({0} {1:F0} km from the Space Center, {2:F1} km up{3})", v.vesselName, farKm, v.altitude / 1000.0, recovery ? ", recovered" : "") : ""));
            BeginFromFlight(v, fc, scene, Kind.SpaceCenter);
        }

        /// <summary>Harmony prefix body for FlightGlobals.setActiveVessel (an unloaded target): true =
        /// Seamless switches in place (KSP's own switch, a save and a scene reload, is skipped).</summary>
        internal static bool TakeOverSwitch(Vessel target, bool force)
        {
            if (stockSwitch) { stockSwitch = false; return false; }
            if (instance == null || target == null || target.loaded) return false;
            try { return instance.TryStartInScene(target, force); }
            catch (Exception e) { Log.Warn("in-place switch not started: " + e); return false; }
        }

        private bool TryStartInScene(Vessel target, bool force)
        {
            if (phase != Phase.Idle || !HighLogic.LoadedSceneIsFlight) return false;
            Vessel v = FlightGlobals.ActiveVessel;
            FlightCamera fc = FlightCamera.fetch;
            if (v == null || target == v || v.mainBody == null || target.mainBody == null || target.protoVessel == null
                || fc == null || fc.GetPivot() == null || ScaledCamera.Instance == null) return false;
            S = Settings.Load();
            if (!S.enabled || !S.vesselSwitchTransition || !S.inSceneSwitch) return false;
            string why = InSceneBlocker(target);
            if (why != null)
            {
                Log.Info("switching to " + target.vesselName + " with a scene reload: " + why);
                return false;
            }
            if (!force)
            {
                // KSP's own checks for a switch (it posts the message when they fail)
                ClearToSaveStatus st = FlightGlobals.ClearToSave();
                if (st != ClearToSaveStatus.CLEAR && st != ClearToSaveStatus.ORBIT_EVENT_IMMINENT) return false;
                if (target.DiscoveryInfo != null && target.DiscoveryInfo.Level != DiscoveryLevels.Owned) return false;
            }
            inSceneSwitch = true;
            inSceneTarget = target;
            Log.Info("in-place switch to " + target.vesselName + " (no scene reload)");
            BeginSwitch(v, fc, target);
            return true;
        }

        /// <summary>Why a craft is switched to with KSP's scene reload, or null. Loaded far from the
        /// active craft, a craft on or near the ground would sit on terrain that is not built yet.</summary>
        private static string InSceneBlocker(Vessel t)
        {
            if (Shots.SurfaceLike(t)) return "it is on or near the ground";
            if (t.vesselType == VesselType.SpaceObject) return "it is a space object";
            CelestialBody b = t.mainBody;
            if (b.atmosphere && t.altitude < b.atmosphereDepth) return "it is inside the atmosphere";
            return null;
        }

        /// <summary>The end of an in-place switch's flight: the camera is at rest on the target's shot.
        /// The target is loaded there (KSP would unload it again this far from the active craft, so
        /// its unload range is lifted until it is the active one), KSP switches to it as to any
        /// loaded craft, and the arrival zoom starts from the same shot.</summary>
        private void SwitchInPlace()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            Vessel target = inSceneTarget;
            if (target == null || target.state == Vessel.State.DEAD || target.protoVessel == null)
            {
                FallBackToReload("the craft is gone");
                return;
            }
            float t0 = Time.realtimeSinceStartup;
            scaledFixOn = false;   // the departure's placement; the arrival sets its own
            bool early = preloadRanges != null && target.loaded;
            VesselRanges saved = preloadRanges ?? target.vesselRanges;
            preloadRanges = null;
            try
            {
                target.vesselRanges = Lifted(saved);
                if (!target.loaded) target.Load();
            }
            catch (Exception e) { Log.Warn("loading " + target.vesselName + ": " + e); }
            if (!target.loaded)
            {
                target.vesselRanges = saved;
                FallBackToReload("the craft did not load");
                return;
            }
            float loaded = Time.realtimeSinceStartup - t0;

            // the departure's camera rig lets go without handing the camera back to the old craft
            try { drv.TakenAway = null; } catch { }
            try { if (drv is CameraRig cr) cr.Release(); else drv.Leave(); } catch { }
            try { retFromFrame = Planetarium.Rotation; retFromFrameSet = true; } catch { retFromFrameSet = false; }
            Vessel old = FlightGlobals.ActiveVessel;
            bool ok;
            try { ok = FlightGlobals.ForceSetActiveVessel(target); }
            catch (Exception e) { Log.Warn("in-place switch: " + e); ok = false; }
            target.vesselRanges = saved;
            if (!ok || FlightGlobals.ActiveVessel != target)
            {
                FallBackToReload("KSP did not switch to it");
                return;
            }
            int parts = 0;
            try { parts = target.parts.Count; } catch { }
            double flightClock = t;
            loadIssued = true;
            loadAt = Time.realtimeSinceStartup;
            measuring = true;
            Unpause();
            Log.Info(string.Format(inv, "switched in place from {0} to {1}: {2} parts {3}, switch done {4:F2} s after the flight ended",
                old != null ? old.vesselName : "?", target.vesselName, parts,
                early ? "loaded ahead" : string.Format(inv, "loaded in {0:F2} s", loaded), Time.realtimeSinceStartup - t0));
            directArrive = directFlight && flightLam != null && flightClock < turnSeconds + travelSeconds;
            directClock = flightClock;
            BeginArrive(target);
        }

        private static VesselRanges Lifted(VesselRanges r)
        {
            var keep = new VesselRanges(r);
            foreach (VesselRanges.Situation s in new[] { keep.prelaunch, keep.landed, keep.splashed, keep.flying, keep.subOrbital, keep.orbit, keep.escaping })
                s.unload = float.MaxValue;
            return keep;
        }

        /// <summary>Loads the target craft a little before the switch, packed (HoldVessels keeps it
        /// so) and still far from the camera: its load and its parts' start (the next frame) no
        /// longer add to the switch's own frame. A failure is left to SwitchInPlace.</summary>
        private void PreloadTarget()
        {
            preloadTried = true;
            Vessel target = inSceneTarget;
            if (target == null || target.loaded || target.state == Vessel.State.DEAD || target.protoVessel == null) return;
            float t0 = Time.realtimeSinceStartup;
            VesselRanges saved = target.vesselRanges;
            try
            {
                target.vesselRanges = Lifted(saved);
                target.Load();
            }
            catch (Exception e) { Log.Warn("loading " + target.vesselName + " ahead: " + e); }
            if (!target.loaded) { target.vesselRanges = saved; return; }
            preloadRanges = saved;
            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0} loaded ahead of the switch in {1:F2} s ({2:F2} s before it)",
                target.vesselName, Time.realtimeSinceStartup - t0, Math.Max(0.0, TimeAtU(directSwitchU) - t)));
        }

        /// <summary>The in-place switch could not be done: KSP's own switch (save, scene reload) runs.</summary>
        private void FallBackToReload(string why)
        {
            Vessel target = inSceneTarget;
            Log.Warn("in-place switch failed (" + why + ") - switching with a scene reload");
            loadIssued = true;   // Fail must not load the scene itself
            try { if (drv is CameraRig cr && FlightCamera.fetch != null) FlightCamera.fetch.ActivateUpdate(); } catch { }
            Fail();
            if (target == null || target.state == Vessel.State.DEAD) return;
            stockSwitch = true;
            bypass = true;
            bool ok = false;
            try { ok = FlightGlobals.ForceSetActiveVessel(target); }
            catch (Exception e) { Log.Warn("switch: " + e.Message); }
            finally { stockSwitch = false; }
            if (!ok) bypass = false;
        }

        private void BeginSwitch(Vessel v, FlightCamera fc, Vessel target)
        {
            PrepareTarget(target);
            Log.Info("switching to " + target.vesselName + " (" + target.mainBody.bodyName + ", " + target.situation + ")");
            BeginFromFlight(v, fc, GameScenes.FLIGHT, Kind.VesselSwitch);
        }

        /// <summary>Texts, the flight's destination and the carried opening shot for a target craft.</summary>
        private void PrepareTarget(Vessel target)
        {
            targetId = target.id;
            switchVessel = target;
            switchVesselSize = Shots.VesselSize(target);
            titleText = target.vesselName;
            detailText = SwitchDetails(target);
            framedBody = null;
            lowerThird = true;
            double sx = 2.0 * S.planetScreenX - 1.0;
            CelestialBody tb = target.mainBody;

            {
                // Fly to the very shot the new scene will start on, wherever the target is.
                Vector3d tp = target.GetWorldPos3D();
                travelBody = tb;
                if (Shots.SurfaceLike(target))
                {
                    travelSubject = () => target.GetWorldPos3D();
                    Shots.Aerial(S, tp, tb, target.altitude, out Vector3d off, out Quaternion rot, out Vector3 ray, out double tan);
                    Carry(tb, true, off, rot, ray, tan);
                    departTarget = anchor =>
                    {
                        CamPose p = Shots.ReaimOnVessel(off, rot, ray, tan);
                        return new CamPose(target.GetWorldPos3D() + p.Off - anchor, p.Rot, p.TanV);
                    };
                }
                else if (inSceneSwitch)
                {
                    // direct flight: straight at the craft (directEnd is set by PlanFlight)
                    carryValid = false;
                    travelSubject = () => target.GetWorldPos3D();
                    travelCenter = () => target.GetWorldPos3D();
                    departTarget = anchor => new CamPose(target.GetWorldPos3D() + directEnd.Off - anchor, directEnd.Rot, directEnd.TanV);
                }
                else
                {
                    travelSubject = () => tb.position;
                    Shot shot = ShotSolver.Solve(S, tp, tb, Shots.SunDir(tb), Shots.VesselSize(target), CameraRig.Aspect);
                    Carry(tb, false, shot.Offset, shot.Rot, Vector3.forward, shot.TanV);
                    departTarget = anchor =>
                    {
                        Vector3d pos = target.GetWorldPos3D();
                        CamPose p = Shots.Reaim(shot, pos, tb, sx, shot.TanV);
                        return new CamPose(pos + p.Off - anchor, p.Rot, p.TanV);
                    };
                }
            }
        }

        private static Quaternion BodyRotation(CelestialBody b)
        {
            Transform tr = b.bodyTransform != null ? b.bodyTransform : b.transform;
            return tr.rotation;
        }

        /// <summary>Stores a target-relative shot in the planet's own frame (world-frame independent:
        /// the flight scene's world axes differ between scenes, the planet's do not).</summary>
        private void Carry(CelestialBody b, bool aerial, Vector3d off, Quaternion rot, Vector3 ray, double tanV)
        {
            Quaternion inv = Quaternion.Inverse(BodyRotation(b));
            carryBody = b;
            carryAerial = aerial;
            carryOff = (Vector3d)(inv * (Vector3)off);
            carryRot = inv * rot;
            carryRay = ray;
            carryTanV = tanV;
            carryValid = true;
        }

        /// <summary>
        /// The departure: a turn to behind the craft facing the destination (craft in the
        /// foreground), then a flight that closes in on the destination planet's centre at a
        /// constant zoom rate (log distance) with the destination locked on screen, easing into the
        /// final shot. Longer for longer trips.
        /// </summary>
        private void PlanFlight(double size, Vector3d anchor)
        {
            double tanV = Math.Tan(S.cameraFov * 0.5 * Math.PI / 180.0);
            Vector3d subject = travelSubject();
            Vector3d Pd = departBody.position;
            // above any terrain; a star's glare fills the view long before its surface (the
            // Sun -> Kerbin flight skimmed the photosphere, showcase video 2026-11-26)
            safeRadius = departBody.isStar ? 3.0 * departBody.Radius
                                           : departBody.Radius + Math.Max(0.05 * departBody.Radius, 10000.0);
            double rv = Math.Max(1.0, (anchor - Pd).magnitude);
            Vector3d uV = (anchor - Pd) / rv;
            bool sameBody = travelBody == departBody;

            // Default turn: just behind the craft, facing the destination, craft in the foreground.
            Vector3d toward = (subject - anchor).normalized;
            Vector3d up = (Vector3d)(departStart.Rot * Vector3.up);
            up = up - toward * Vector3d.Dot(up, toward);
            if (up.sqrMagnitude < 1e-6) up = ShotSolver.Perp(toward);
            up = up.normalized;
            double back = Math.Max(30.0, 7.0 * size);
            Vector3d off = -toward * back + up * (0.22 * back);

            // A planet-scale rise is needed only when the destination is not in the camera's straight
            // line of sight: behind the planet (a craft on the far side), or a direct in-place switch
            // from a low start (the craft in a very low orbit of the same planet sits inside the safe
            // sphere, so a climb clear of it is wanted). A surface destination on the near side (a
            // landed craft on the same planet, the launch site, the Space Center) goes straight to the
            // shot with the continuous pan: the floor never lets the camera dip below where the flight
            // started, the soft terrain floor keeps it above the ground, and the flight does not climb
            // to a clear point and zoom back down to a 46 km aerial view just to arrive at it.
            bool low = rv < safeRadius;
            // a subject above this planet's surface (a craft in orbit of it) counts too: without the
            // swing below, the zoom to a craft on the far side went through the planet, was pushed
            // along its surface by the floor and jumped 347 km where the push flipped sides
            // (pad -> Kerbin orbit, frame probe 2026-11-28)
            double rSubject = (subject - Pd).magnitude;
            bool subjectAbove = !sameBody || rSubject > departBody.Radius * 1.01;
            bool blocked = subjectAbove && !SegmentClears(anchor + off, subject, Pd, safeRadius);
            bool clear = !noRise && (blocked || (low && inSceneSwitch));
            riseRequired = clear;
            if (clear)
            {
                double rm = Math.Max(rv, 1.3 * safeRadius);
                // the same planet, not a direct flight (the Space Center's aerial view after a
                // recovery): rise only to the end's height - it went up to 219 km and back to 46 km
                bool directPlanned = inSceneSwitch && switchVessel != null && travelCenter != null;
                if (sameBody && !directPlanned)
                {
                    double endR = (anchor + departTarget(anchor).Off - Pd).magnitude;
                    rm = Math.Max(rv, Math.Min(rm, Math.Max(safeRadius, endR)));
                }
                Vector3d dirM = uV;
                if (subjectAbove)
                {
                    // swung around the planet until the line from the clear point to the subject
                    // clears it: the two tangent angles (from the clear point and from the subject;
                    // a far subject gives 90 deg, the old rule), less 5 deg
                    Vector3d tdir = (subject - Pd).normalized;
                    double theta = Math.Acos(Math.Max(-1.0, Math.Min(1.0, Vector3d.Dot(uV, tdir))));
                    double thetaMax = Math.Acos(Math.Min(1.0, safeRadius / rm)) + Math.Acos(Math.Min(1.0, safeRadius / Math.Max(1.0, rSubject)))
                                      - 5.0 * Math.PI / 180.0;
                    if (theta > thetaMax)
                    {
                        Vector3d axis = Vector3d.Cross(uV, tdir);
                        if (axis.sqrMagnitude < 1e-10) axis = Vector3d.Cross(uV, up);
                        if (axis.sqrMagnitude < 1e-10) axis = ShotSolver.Perp(uV);
                        dirM = ShotSolver.Rotate(uV, axis.normalized, theta - thetaMax).normalized;
                    }
                }
                off = Pd + dirM * rm - anchor;
                up = dirM;
            }
            Quaternion rot = ShotSolver.AimAnyRay(subject - (anchor + off), new Vector3d(0, 0, 1), up);
            departMid = new CamPose(off, rot, tanV);

            directFlight = inSceneSwitch && switchVessel != null && travelCenter != null;
            if (directFlight) PlanDirect(anchor + (clear ? off : departStart.Off));

            CamPose end = departTarget(anchor);
            Vector3d P = TravelCenter();
            double dm = Math.Max(1.0, (anchor + off - P).magnitude);
            double de = Math.Max(1.0, (anchor + end.Off - P).magnitude);
            double decades = Math.Abs(Math.Log(dm / de));
            turnSeconds = S.departTurnSeconds;
            if (noRise) turnSeconds = Math.Min(turnSeconds, 1.0);   // a short hop: a quick turn
            if (clear)   // a longer rise gets a little more time
                turnSeconds += Math.Min(2.0, 0.2 * Math.Log(Math.Max(1.0, off.magnitude / Math.Max(1.0, departStart.Off.magnitude))));
            travelSeconds = Math.Min(S.departMaxSeconds, S.departSeconds + 0.35 * decades);
            RetimeFlight(anchor);
            turnW = 1.0;
            DepartPoseAt(0.0, anchor, out _, out Quaternion r0, out _, out _);
            turnFix = Quaternion.Inverse(r0) * departStart.Rot;
            if (directFlight) FindDirectSwitch(anchor);
            turnW = 0.0;
            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "flight: {0}{1:F0} km to {2:F0} km from {3}'s centre, {4:F1} s",
                clear ? (blocked ? "rise first (destination behind the planet), " : "rise first, ") : "",
                dm / 1000.0, de / 1000.0, travelBody.bodyName, turnSeconds + travelSeconds));
        }

        private Vector3d TravelCenter() { return travelCenter != null ? travelCenter() : travelBody.position; }

        /// <summary>The opening turn: an ease-out (it reads as moving at once) whose first <paramref
        /// name="ramp"/> (a fraction of the turn, ~0.15 s) is a cubic Hermite from rest into it, matching
        /// its value and speed there - it no longer starts at full speed from a standing camera.</summary>
        private static double TurnEase(double x, double ramp)
        {
            x = Math.Max(0.0, Math.Min(1.0, x));
            double a = Math.Max(1e-3, Math.Min(0.5, ramp));
            if (x >= a) return 1.0 - (1.0 - x) * (1.0 - x) * (1.0 - x);
            double p1 = 1.0 - (1.0 - a) * (1.0 - a) * (1.0 - a);
            double m1 = 3.0 * (1.0 - a) * (1.0 - a) * a;   // the ease-out's slope at a, per unit of t = x / a
            double t = x / a;
            return p1 * (3.0 * t * t - 2.0 * t * t * t) + m1 * (t * t * t - t * t);
        }

        private static double Smooth01(double x)
        {
            if (x <= 0) return 0;
            if (x >= 1) return 1;
            return x * x * (3.0 - 2.0 * x);
        }

        /// <summary>Does the straight line from a to b stay outside the sphere?</summary>
        private static bool SegmentClears(Vector3d a, Vector3d b, Vector3d centre, double radius)
        {
            Vector3d d = b - a;
            double l2 = d.sqrMagnitude;
            double t = l2 > 0 ? Math.Max(0.0, Math.Min(1.0, Vector3d.Dot(centre - a, d) / l2)) : 0.0;
            return (a + d * t - centre).magnitude >= radius;
        }

        /// <summary>Pushes a point radially out of a sphere.</summary>
        private static Vector3d OutsideSphere(Vector3d p, Vector3d centre, double radius)
        {
            Vector3d rel = p - centre;
            double r = rel.magnitude;
            return r < radius && r > 1.0 ? centre + rel * (radius / r) : p;
        }

        /// <summary>Safety net above the actual terrain (not the sphere), soft so it never shows as a
        /// glide along a fixed height.</summary>
        private Vector3d TerrainClamp(Vector3d cam)
        {
            try { return SoftGround(departBody, cam, 4.0, 8.0); }
            catch { return cam; }
        }

        /// <summary>Vessel card: type and situation, Ap/Pe when in space, crew, mission time.</summary>
        private static string SwitchDetails(Vessel v)
        {
            var lines = new System.Collections.Generic.List<string>();
            string sit;
            try { sit = Vessel.GetSituationString(v); } catch { sit = v.situation.ToString(); }
            lines.Add(sit);
            try
            {
                if (v.orbit != null && (v.situation == Vessel.Situations.ORBITING || v.situation == Vessel.Situations.SUB_ORBITAL
                                        || v.situation == Vessel.Situations.ESCAPING))
                {
                    string pe = Loc.T("Pe", ArrivalText.Dist(v.orbit.PeA));
                    lines.Add(v.orbit.eccentricity < 1.0 ? Loc.T("Ap", ArrivalText.Dist(v.orbit.ApA)) + "   \u00b7   " + pe : pe);
                }
            }
            catch { }
            string next = CardFacts.NextEvent(v);
            if (next != null) lines.Add(next);
            int crew = 0;
            try { crew = v.loaded ? v.GetCrewCount() : (v.protoVessel != null ? v.protoVessel.GetVesselCrew().Count : 0); } catch { }
            if (crew > 0) lines.Add(Loc.Count("KerbalsAboard", crew));
            string mt = ArrivalText.MissionTime(v.missionTime);
            if (mt != null) lines.Add(mt);
            return string.Join("\n", lines.ToArray());
        }

        private static string SafeDate()
        {
            try { return KSPUtil.PrintDate(Planetarium.GetUniversalTime(), false); } catch { return ""; }
        }

        /// <summary>Hide orbit lines, icons and nodes in the CURRENT scene; the snapshot is restored on cleanup.</summary>
        private void HideOrbits()
        {
            if (sceneOrbits != null) return;
            sceneOrbits = OrbitLines.Hide();
        }

        private void RestoreOrbits()
        {
            if (sceneOrbits == null) return;
            sceneOrbits.Restore();
            sceneOrbits = null;
        }

        // ------------------------------------------------------------------ frame loop

        private void Update()
        {
            WatchStockMask();
            ScenePreload.Poll(phase == Phase.Idle);
            HideModHuds();
            HideCanvases();
            if (phase == Phase.Idle)
            {
                if (double.IsNaN(kscLat) && HighLogic.LoadedScene == GameScenes.SPACECENTER) RememberKsc();
                return;
            }
            if (measuring)
            {
                float dt = Time.unscaledDeltaTime;
                if (dt > 0.1f) { stallFrames++; if (dt > maxStall) maxStall = dt; smooth = 0; }
                else smooth++;
            }
            try { Step(); WatchCard(); }
            catch (Exception e)
            {
                Log.Warn("transition failed, loading normally: " + e);
                Fail();
            }
            // orbit renderers added after the hiding (the craft made active by an in-place switch)
            try { if (sceneOrbits != null) sceneOrbits.Keep(); } catch { }
        }

        private const float AudioFadeOutSeconds = 0.3f, AudioFadeInSeconds = 1f;
        private float audioGain = 1f;   // 1 = the game's own volume, 0 = silent
        private bool audioHeld;
        /// <summary>A transition has the listener's volume (muted, or fading back in): the game's
        /// VolumeNormalizer is kept from moving it.</summary>
        internal static bool HoldingAudio => instance != null && instance.audioHeld;

        /// <summary>
        /// Setting muteAudio: no sound for the length of a transition. The old scene's sounds, the
        /// music and whatever the new scene starts while it loads all go through the one listener,
        /// whose volume is the game's master volume: it fades to zero when a transition starts and
        /// back when it is done. The game's own volume control (VolumeNormalizer, which eases the
        /// listener back towards the master volume every Update) is switched off meanwhile by
        /// HarmonyHook; set in LateUpdate all the same, in case that patch is missing.
        /// </summary>
        private void HoldAudio()
        {
            bool mute = phase != Phase.Idle && S != null && S.muteAudio;
            if (!mute && !audioHeld) return;
            audioHeld = true;
            // a long frame (the load itself) does not jump the fade
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            audioGain = Mathf.MoveTowards(audioGain, mute ? 0f : 1f, dt / (mute ? AudioFadeOutSeconds : AudioFadeInSeconds));
            float volume = GameSettings.MASTER_VOLUME * audioGain;
            if (AudioListener.volume != volume) AudioListener.volume = volume;
            if (!mute && audioGain >= 1f) audioHeld = false;
        }

        private void LateUpdate()
        {
            HoldAudio();
            if (phase == Phase.ArriveKsc) { try { KscApply(false); } catch { } return; }
            if (phase != Phase.Depart && phase != Phase.Capture && phase != Phase.Arrive) return;
            try { ApplyCurrent(false); } catch { }
        }

        /// <summary>The transition clock's step this frame: the frame time (at most 1/30 s, so a stall
        /// pauses the move instead of jumping it) divided by transitionTimeScale. Every leg runs
        /// on this clock (flights, zooms, holds, card fades); waits for the scene and their
        /// time-outs are counted in real seconds (Speed() back out where they use the clock).
        /// transitionTimeScale is a duration scale: 1.5 = every leg takes 1.5 x as long.</summary>
        private double Tick() { return Math.Min(Time.unscaledDeltaTime, 1.0 / 30.0) * Speed(); }
        private double Speed() { return S != null ? 1.0 / Math.Max(0.25, (double)S.transitionTimeScale) : 1.0; }

        /// <summary>QuickGoTo calls InputLockManager.ClearControlLocks() right after its scene call,
        /// which took our lock away for the departure (keys reached the camera and the craft).</summary>
        private static void KeepLocked()
        {
            try { if (InputLockManager.GetControlLock(LockId) == ControlTypes.None) InputLockManager.SetControlLock(ControlTypes.All, LockId); }
            catch { }
        }

        private void Step()
        {
            switch (phase)
            {
                case Phase.Depart:
                    t += Tick();
                    KeepLocked();
                    WatchMusic();
                    HoldVessels();
                    if (S.frameProbe && directFlight && departApplied && !probeStarted && FlightU(t + 0.05) >= directSwitchU) StartSwitchProbe();
                    if (inSceneSwitch && directFlight && departApplied && !preloadTried
                        && FlightU(t + preloadLeadSeconds * Speed()) >= directSwitchU && FlightU(t) < directSwitchU)
                        PreloadTarget();
                    if (inSceneSwitch && (!departAlive() || t >= turnSeconds + travelSeconds || (directFlight && departApplied && FlightU(t) >= directSwitchU)))
                    { SwitchInPlace(); break; }
                    if (!departAlive()) { Freeze(false); break; }
                    ApplyCurrent(true);
                    if (t >= turnSeconds + travelSeconds && (turn.Settled || t >= turnSeconds + travelSeconds + TurnSettleMax))
                    {
                        if (kind == Kind.SaveLoad) CaptureMenuView();
                        phase = Phase.Capture;
                        overlay.BeginSceneCapture();
                        StartCoroutine(CaptureAtEndOfFrame());
                    }
                    break;

                case Phase.Capture:
                    HoldVessels();
                    ApplyCurrent(true);
                    break;

                case Phase.PendingLoad:
                    KscTerrainOn(true);
                    Unpause();
                    phase = Phase.Loading;
                    t = 0;
                    loadIssued = true;
                    loadAt = Time.realtimeSinceStartup;
                    measuring = true;
                    stockEndPending = false;
                    bypass = true;
                    HighLogic.LoadScene(targetScene);
                    break;

                case Phase.Loading:
                    t += Time.unscaledDeltaTime;
                    LoadingFrame();
                    break;

                case Phase.Arrive:
                    ArriveStep();
                    break;

                case Phase.ArriveKsc:
                    KscStep();
                    break;

                case Phase.Reveal:
                    t += Tick();
                    RevealFrame();
                    break;
            }
        }

        /// <summary>Depart / Arrive camera pose for the current time.</summary>
        private void ApplyCurrent(bool withOverlay)
        {
            if (phase == Phase.Arrive) { ArriveApply(withOverlay); return; }
            if (staticDepart)
            {
                if (doorLook) ApplyDoorLook();
                if (withOverlay) overlay.Apply(DepartCard(Vector3d.zero, Quaternion.identity, 1.0));
                return;
            }
            Vector3d anchor = departAnchor();
            Vector3d cam;
            Quaternion rot;
            double tanV, weight;
            if (pullBack)
            {
                // straight back along the view, slow at first and ever faster (log distance ~ s^2)
                double s = Math.Min(1.0, t / Math.Max(0.1, turnSeconds + travelSeconds));
                double d = pullFrom * (Math.Exp(Math.Log(pullTo / pullFrom) * s * s) - 1.0);
                Vector3d back = (Vector3d)(departStart.Rot * Vector3.back);
                // The pull must never run toward the departure planet: the view can be pointed
                // off it (at the craft on the ground, the horizon, the Sun), and the pull then
                // plunged straight into it. Cut the toward-the-planet part of the pull direction
                // (a pull that runs mostly at the planet rises off it instead) - the radius can
                // only grow, so the camera can only recede and never gets closer than the start.
                if (departBody != null && departBody.Radius > 0)
                {
                    Vector3d rel = anchor + departStart.Off - departBody.position;
                    double rStart = rel.magnitude;
                    if (rStart > departBody.Radius * 1.001)
                    {
                        Vector3d outward = rel / rStart;
                        Vector3d toward = -outward;
                        double towardDot = Vector3d.Dot(back, toward);   // > 0 = the pull runs at the planet
                        if (towardDot > 0.0)
                        {
                            Vector3d cut = back - toward * towardDot;   // the side-and-away part
                            back = cut.sqrMagnitude < 0.15f ? outward : cut.normalized;
                        }
                    }
                }
                cam = anchor + departStart.Off + back * d;
                rot = departStart.Rot;
                tanV = departStart.TanV;
                weight = 0.0;
                departApplied = true;
            }
            else
            {
            // the turn starts at once and settles (ease-out): an ease-in read as "not moving yet"
            turnW = TurnEase(Math.Min(1.0, t / Math.Max(0.05, S.departTurnSeconds)), 0.15 / Math.Max(0.15, S.departTurnSeconds));
            double u = FlightU(t);
            if (directFlight) u = Math.Min(u, directSwitchU);   // the rest is flown as the arrival
            lastU = u;
            departApplied = true;
            DepartPoseAt(u, anchor, out cam, out rot, out tanV, out weight);
            }
            cam = TerrainClamp(cam);
            rot = Turn(rot);
            drv.Apply(cam, rot, tanV, weight);
            // the terrain by the camera's altitude: the Space Center never does it, and in flight
            // KSP's own switch waits on game time (PQS.UpdateSphere: WaitForSeconds), which the
            // departure has frozen - a climb from a low craft (or out of the map view, which had
            // switched the terrain on at the craft) kept Scatterer's close-up mode out in space,
            // where it draws no atmosphere (2026-11-28)
            if (drv is CameraRig)
            {
                if (HighLogic.LoadedScene == GameScenes.SPACECENTER) KscTerrainSwitch(FlightGlobals.GetHomeBody(), cam);
                else if (HighLogic.LoadedSceneIsFlight && FlightGlobals.currentMainBody != null) KscTerrainSwitch(FlightGlobals.currentMainBody, cam);
            }
            lastCam = cam; lastRot = rot; lastTanV = tanV;
            SetDepartScaledFix(cam);
            if (withOverlay)
                overlay.Apply(DepartCard(cam, rot, tanV));
        }

        /// <summary>The departure's scaled camera placed from the camera pose itself (double
        /// precision, this frame), against the planet that looks biggest from there. Left to KSP it
        /// follows the local camera's float position - millions of km from the origin on a long
        /// flight - and a frame late: the planet sat 0.2-0.5 deg off and jumped ~1.4 deg (25-30 px)
        /// on every slow frame (frame probe, flight -> Space Center, 2026-11-26).</summary>
        private void SetDepartScaledFix(Vector3d cam)
        {
            scaledFixOn = false;
            try
            {
                CelestialBody best = null;
                double bestK = double.MaxValue;
                var bodies = FlightGlobals.Bodies;
                for (int i = 0; i < bodies.Count; i++)
                {
                    CelestialBody b = bodies[i];
                    if (b == null || b.scaledBody == null || b.Radius <= 0) continue;
                    double k = (cam - b.position).magnitude / b.Radius;
                    if (k < bestK) { bestK = k; best = b; }
                }
                if (best == null) return;
                scaledFixBody = best;
                scaledFixRel = cam - best.position;
                scaledFixOn = true;
                if (!scaledFixHooked) { Camera.onPreCull += ScaledFixPreCull; scaledFixHooked = true; }
            }
            catch { scaledFixOn = false; }
        }

        /// <summary>The departure's camera pose at path position u (0..1): the turn (to departMid)
        /// then the zoom, or one continuous pan when no rise is needed.</summary>
        private void DepartPoseAt(double u, Vector3d anchor, out Vector3d cam, out Quaternion rot, out double tanV, out double weight)
        {
            PathPoseAt(u, anchor, out cam, out rot, out tanV, out weight);
            if (directFlight)
            {
                // never through the craft's planet: above half the craft's altitude (or the
                // start's height, when the flight starts lower on that planet)
                Vector3d bp = travelBody.position;
                double R = travelBody.Radius;
                double rv = (travelSubject() - bp).magnitude;
                double rMin = R + 0.5 * Math.Max(0.0, rv - R);
                double rs = (anchor + departStart.Off - bp).magnitude;
                cam = OutsideSphere(cam, bp, Math.Min(rMin, Math.Max(R * 1.001, rs)));
            }
            // what is left of the opening turn (the current view against the path's first view)
            if (turnW < 1.0) rot = rot * Quaternion.Slerp(turnFix, Quaternion.identity, (float)turnW);
        }

        private void PathPoseAt(double u, Vector3d anchor, out Vector3d cam, out Quaternion rot, out double tanV, out double weight)
        {
            Vector3d Pd = departBody.position;
            if (!riseRequired)
            {
                // A single continuous pan: straight from the current pose to the final shot.
                CamPose end = departTarget(anchor);
                Vector3d endCam = anchor + end.Off;
                Vector3d P = TravelCenter();
                Vector3d um = anchor + departStart.Off - P, ue = endCam - P;
                double dm = Math.Max(1.0, um.magnitude), de = Math.Max(1.0, ue.magnitude);
                double dist = Math.Exp(Math.Log(dm) + (Math.Log(de) - Math.Log(dm)) * u);
                double wd = directFlight ? DirectDirWeight(dist, dm, de) : u;
                Vector3 dir = Vector3.Slerp((Vector3)(um / dm), (Vector3)(ue / de), (float)wd).normalized;
                cam = P + (Vector3d)dir * dist;

                // destination locked on screen: centred at first (the opening turn, on its own clock,
                // brings it there from wherever it is in the current view), then to its final spot
                Vector3d subject = travelSubject();
                Vector3 endRay = (Quaternion.Inverse(end.Rot) * (Vector3)(subject - endCam).normalized).normalized;
                Vector3 startRay = Vector3.forward;
                Vector3 ray = Vector3.Lerp(startRay, endRay, (float)u).normalized;
                Vector3 up = Vector3.Slerp(departStart.Rot * Vector3.up, end.Rot * Vector3.up, (float)u);
                rot = ShotSolver.AimAnyRay(subject - cam, (Vector3d)ray, (Vector3d)up);
                // what aiming leaves over at the start (a roll, or the whole turn when the
                // destination was out of view) is taken out by DepartPoseAt over departTurnSeconds;
                // what it leaves at the end, over the whole leg (squeezed into its last 15 % it was a
                // visible twist just as the shot landed)
                rot = SpreadEnd(rot, end.Rot, ShotSolver.AimAnyRay(subject - endCam, (Vector3d)endRay, (Vector3d)(end.Rot * Vector3.up)), u);
                tanV = Math.Exp(Math.Log(departStart.TanV) + (Math.Log(end.TanV) - Math.Log(departStart.TanV)) * u);
                weight = 0.3 + 0.7 * u;

                double floor = Math.Min(safeRadius, (anchor + departStart.Off - Pd).magnitude);
                if (departBody == travelBody) floor = Math.Min(floor, (endCam - Pd).magnitude);
                // planet-scale flights only: a hop to a building is kept up by the soft terrain floor
                if (!noRise) cam = OutsideSphere(cam, Pd, floor);
                // the flight curves around the building's middle, but a corner or a crane can still
                // catch a path: push the camera out of the building (a little margin)
                if (noRise && facadeBoxValid) cam = OutsideBox(cam, facadeBoxCentre, facadeBoxExtents, facadeBoxRot, 8.0);
            }
            else
            {
                // the climb and the zoom overlap and blend: one ending at rest and the other starting
                // in another direction made a corner the steady pacing ran straight through
                double uMid = flightUMid;
                double del = 0.3 * Math.Min(uMid, 1.0 - uMid);
                if (del < 1e-4)
                {
                    if (u < uMid) RiseLeg(uMid > 0.0 ? Math.Min(1.0, u / uMid) : 1.0, anchor, out cam, out rot, out tanV, out weight);
                    else ZoomLeg(Math.Min(1.0, Math.Max(0.0, (u - uMid) / Math.Max(0.0001, 1.0 - uMid))), anchor, out cam, out rot, out tanV, out weight);
                    return;
                }
                double a0 = uMid - del, a1 = uMid + del;
                double sR = Math.Min(1.0, u / a1), sZ = Math.Min(1.0, Math.Max(0.0, (u - a0) / (1.0 - a0)));
                if (u <= a0) { RiseLeg(sR, anchor, out cam, out rot, out tanV, out weight); return; }
                if (u >= a1) { ZoomLeg(sZ, anchor, out cam, out rot, out tanV, out weight); return; }
                RiseLeg(sR, anchor, out Vector3d cR, out Quaternion rR, out double tR, out double wR);
                ZoomLeg(sZ, anchor, out Vector3d cZ, out Quaternion rZ, out double tZ, out double wZ);
                double w = Smooth01((u - a0) / (a1 - a0));
                cam = cR + (cZ - cR) * w;
                rot = Quaternion.Slerp(rR, rZ, (float)w);
                tanV = Math.Exp(Math.Log(tR) + (Math.Log(tZ) - Math.Log(tR)) * w);
                weight = wR + (wZ - wR) * w;
                double floor = Math.Min(safeRadius, Math.Min((anchor + departStart.Off - Pd).magnitude, (anchor + departMid.Off - Pd).magnitude));
                cam = OutsideSphere(cam, Pd, floor);
            }
        }

        /// <summary>The climb to the clear point (departMid), s 0..1.</summary>
        private void RiseLeg(double s, Vector3d anchor, out Vector3d cam, out Quaternion rot, out double tanV, out double weight)
        {
            Vector3d Pd = departBody.position;
            CamPose p = CamPose.Blend(departStart, departMid, s);
            tanV = p.TanV; weight = 0.3 * s;
            // around the planet's centre: the altitude on a log scale (up first), the direction
            // turning after it. Blended along the straight line, a swing to the far side cut
            // through the planet and the floor pushed it along the cloud tops (Kerbin -> Mun,
            // Sun -> Kerbin), and the climb from the pad was spent in a few frames.
            Vector3d a = anchor + departStart.Off - Pd, b = anchor + departMid.Off - Pd;
            double la = Math.Max(1.0, a.magnitude), lb = Math.Max(1.0, b.magnitude);
            double R = departBody.Radius;
            double ha = Math.Max(1.0, la - R), hb = Math.Max(1.0, lb - R);
            double sh = Smooth01(s / 0.7);
            double h = Math.Exp(Math.Log(ha) + (Math.Log(hb) - Math.Log(ha)) * sh);
            // the swing around the planet waits until the camera is clear of its highest terrain:
            // started 20 % in (a few hundred metres up from the pad) it flew through the mountains
            // (the height reaches hClear at sClear; the swing runs from there to the end of the climb)
            double hClear = Math.Max(5000.0, HighestTerrain(departBody) + 2000.0);
            double sClear = 0.2;
            if (hb > hClear && ha < hClear)
            {
                double f = (Math.Log(hClear) - Math.Log(ha)) / Math.Max(1e-6, Math.Log(hb) - Math.Log(ha));
                double x = 0.5 - Math.Sin(Math.Asin(Math.Max(-1.0, Math.Min(1.0, 1.0 - 2.0 * f))) / 3.0);   // smoothstep's inverse
                sClear = Math.Min(0.9, 0.7 * x);
            }
            else if (ha >= hClear) sClear = 0.0;
            double sd = Smooth01((s - sClear) / Math.Max(1e-3, 1.0 - sClear));
            Vector3 dirR = Vector3.Slerp((Vector3)(a / la), (Vector3)(b / lb), (float)sd).normalized;
            cam = Pd + (Vector3d)dirR * (R + h);
            // the first moments keep the exact start (the direction from the planet's centre is
            // float precision: centimetres at Kerbin, a few hundred metres at the Sun)
            if (s < 0.02) cam = Vector3d.Lerp(anchor + departStart.Off, cam, s / 0.02);
            Vector3 upR = Vector3.Slerp(departStart.Rot * Vector3.up, departMid.Rot * Vector3.up, (float)s);
            // a subject above the surface that the planet hides (a craft on the far side) is looked for
            // at the horizon; the planet itself or a place on it (the Space Center, a planet shot's
            // centre) is looked at - lifted, the view of the centre turned to an arbitrary point on
            // the horizon (recovery / Space Center from a landed craft, 2026-11-28)
            Vector3d look = travelSubject() - cam;
            if ((travelSubject() - Pd).magnitude > departBody.Radius * 1.01) look = AboveHorizonOf(look, cam - Pd, departBody.Radius);
            rot = ShotSolver.AimAnyRay(look, new Vector3d(0, 0, 1), (Vector3d)upR);
            // never lower than where the camera started (or the clear height, if it started above it)
            double floor = Math.Min(safeRadius, Math.Min((anchor + departStart.Off - Pd).magnitude, (anchor + departMid.Off - Pd).magnitude));
            cam = OutsideSphere(cam, Pd, floor);
        }

        /// <summary>The highest terrain above the planet's radius (its terrain's own maximum; 1 % of the
        /// radius when unknown; 0 without terrain).</summary>
        private static double HighestTerrain(CelestialBody b)
        {
            try
            {
                if (b == null || b.pqsController == null) return 0.0;
                double m = b.pqsController.radiusMax - b.Radius;
                return m > 0.0 && m < 0.2 * b.Radius ? m : 0.01 * b.Radius;
            }
            catch { return b != null ? 0.01 * b.Radius : 0.0; }
        }

        /// <summary>A direction to look in from <paramref name="rel"/> (the camera, from the planet's
        /// centre): when it points into the planet, lifted to the horizon (+2 deg) towards it - the
        /// climb looked at a craft on the far side through the ground, a turn of over 100 deg into the
        /// planet right at the start.</summary>
        private static Vector3d AboveHorizonOf(Vector3d dir, Vector3d rel, double R)
        {
            double r = rel.magnitude, d = dir.magnitude;
            if (r <= R * 1.0001 || d < 1e-6) return dir;
            Vector3d n = -rel / r, v = dir / d;                       // nadir, view
            double alpha = Math.Asin(Math.Min(1.0, R / r)) + 2.0 * Math.PI / 180.0;   // the horizon's angle from the nadir
            double beta = Math.Acos(Math.Max(-1.0, Math.Min(1.0, Vector3d.Dot(v, n))));
            if (beta >= alpha) return dir;
            // only when the planet really is in the way (not a subject in front of it)
            double b = Vector3d.Dot(-rel, v);
            double c = rel.sqrMagnitude - R * R;
            double disc = b * b - c;
            if (disc < 0.0) return dir;
            double hit = b - Math.Sqrt(disc);
            if (hit <= 0.0 || hit >= d) return dir;
            Vector3d side = v - n * Vector3d.Dot(v, n);
            if (side.sqrMagnitude < 1e-12) side = ShotSolver.Perp(n);
            side = side.normalized;
            return (n * Math.Cos(alpha) + side * Math.Sin(alpha)) * d;
        }

        /// <summary>The zoom from the clear point to the final shot, s 0..1.</summary>
        private void ZoomLeg(double s, Vector3d anchor, out Vector3d cam, out Quaternion rot, out double tanV, out double weight)
        {
            Vector3d Pd = departBody.position;
            CamPose end = departTarget(anchor);
            Vector3d endCam = anchor + end.Off;
            Vector3d P = TravelCenter();
            Vector3d um = anchor + departMid.Off - P, ue = endCam - P;
            double dm = Math.Max(1.0, um.magnitude), de = Math.Max(1.0, ue.magnitude);
            double dist = Math.Exp(Math.Log(dm) + (Math.Log(de) - Math.Log(dm)) * s);
            double wd = directFlight ? DirectDirWeight(dist, dm, de) : s;
            Vector3 dir = Vector3.Slerp((Vector3)(um / dm), (Vector3)(ue / de), (float)wd).normalized;
            cam = P + (Vector3d)dir * dist;

            // destination locked on screen: from the centre of the view to its final spot
            Vector3d subject = travelSubject();
            Vector3 endRay = (Quaternion.Inverse(end.Rot) * (Vector3)(subject - endCam).normalized).normalized;
            Vector3 ray = Vector3.Lerp(Vector3.forward, endRay, (float)s).normalized;
            Vector3 up = Vector3.Slerp(departMid.Rot * Vector3.up, end.Rot * Vector3.up, (float)s);
            rot = ShotSolver.AimAnyRay(subject - cam, (Vector3d)ray, (Vector3d)up);
            rot = SpreadEnd(rot, end.Rot, ShotSolver.AimAnyRay(subject - endCam, (Vector3d)endRay, (Vector3d)(end.Rot * Vector3.up)), s);
            tanV = Math.Exp(Math.Log(departMid.TanV) + (Math.Log(end.TanV) - Math.Log(departMid.TanV)) * s);
            weight = 0.3 + 0.7 * s;

            // safety net: never below the clear height of the planet being left (or, when it is
            // also the destination, never below the lower of the two ends of the flight)
            double floor = Math.Min(safeRadius, (anchor + departMid.Off - Pd).magnitude);
            if (departBody == travelBody) floor = Math.Min(floor, (endCam - Pd).magnitude);
            cam = OutsideSphere(cam, Pd, floor);
        }

        /// <summary>A leg aims by "subject at this spot on screen, this way up"; its end pose may differ
        /// from that aim by a little (mostly roll). The difference is taken out over the whole leg
        /// (smoothstep), so the leg still ends exactly on its pose.</summary>
        private static Quaternion SpreadEnd(Quaternion aim, Quaternion endRot, Quaternion aimAtEnd, double s)
        {
            Quaternion res = endRot * Quaternion.Inverse(aimAtEnd);
            return Quaternion.Slerp(Quaternion.identity, res, (float)Smooth01(s)) * aim;
        }

        // ------------------------------------------------------------------ flight timing

        // The path is walked by "perceived distance": the log of the distance to the nearer of the
        // two planets plus the turning of the view. Driving the old S-curve straight in path position
        // left a far planet at a thousandfold distance change in the first moments (the path is a log
        // zoom on the destination): a jerk through several planets. Now speed and acceleration along
        // the perceived distance are capped (flightMaxRate, flightMaxAccel): long trips start and end
        // gently and take a few seconds more.
        private double[] flightLam;            // perceived distance at u = i / (n - 1)
        private double flightUMid;             // path position where the turn ends (rise flights)
        private double flightRamp, flightPeak, flightLen, flightProfileT, flightT;

        private double FlightU(double time)
        {
            if (flightLam == null || flightLen <= 1e-9)
                return Overlay.Ease((float)Math.Min(1.0, time / Math.Max(0.0001, turnSeconds + travelSeconds)));
            double tau = Math.Min(flightProfileT, Math.Max(0.0, time * flightProfileT / Math.Max(1e-6, flightT)));
            double lam = ProfileAt(tau);
            // invert the table
            int n = flightLam.Length;
            if (lam <= 0.0) return 0.0;
            if (lam >= flightLen) return 1.0;
            int lo = 0, hi = n - 1;
            while (hi - lo > 1) { int mid = (lo + hi) >> 1; if (flightLam[mid] < lam) lo = mid; else hi = mid; }
            double a = flightLam[lo], b = flightLam[hi];
            double f = b > a ? (lam - a) / (b - a) : 0.0;
            return (lo + f) / (n - 1);
        }

        /// <summary>Distance along the profile: a cosine ramp up to the peak rate (acceleration at
        /// most flightMaxAccel), a cruise, the same ramp down.</summary>
        private double ProfileAt(double tau)
        {
            double Ta = flightRamp, Vp = flightPeak, T = flightProfileT;
            if (tau <= 0.0) return 0.0;
            if (tau >= T) return flightLen;
            if (tau < Ta) return Vp * (0.5 * tau - Ta / (2.0 * Math.PI) * Math.Sin(Math.PI * tau / Ta));
            double rampLen = 0.5 * Vp * Ta;
            if (tau <= T - Ta) return rampLen + Vp * (tau - Ta);
            double r = T - tau;
            return flightLen - Vp * (0.5 * r - Ta / (2.0 * Math.PI) * Math.Sin(Math.PI * r / Ta));
        }

        /// <summary>Measures the planned path and sets its timing (turnSeconds + travelSeconds).</summary>
        private void RetimeFlight(Vector3d anchor)
        {
            flightLam = null;
            double total0 = Math.Max(0.0001, turnSeconds + travelSeconds);
            flightUMid = Overlay.Ease((float)Math.Min(1.0, turnSeconds / total0));
            try
            {
                const int n = 301;
                var lam = new double[n];
                Vector3d Po = departBody.position;
                Vector3d Pt = TravelCenter();
                bool one = travelBody == departBody;
                Vector3d prevCam = Vector3d.zero; Vector3 prevFwd = Vector3.forward; double prevTan = 1.0, prevNear = 1.0;
                // Leaving a craft: the pull-away from it counts too (up to 20 times the starting
                // distance). Measured only against the planets, the first tens of km cost nothing,
                // and the craft vanished in the first frames, before the camera seemed to move.
                double craft0 = Math.Max(1.0, departStart.Off.magnitude);
                bool fromCraft = departFromFlight && departVessel != null;
                double prevCraft = craft0;
                for (int i = 0; i < n; i++)
                {
                    double u = (double)i / (n - 1);
                    DepartPoseAt(u, anchor, out Vector3d cam, out Quaternion rot, out double tanV, out _);
                    // height above the surfaces (a craft target: its distance): measured to the
                    // centre, the climb from the pad to 219 km was 0.3 e-folds and took a few frames
                    double near = (cam - Pt).magnitude - (travelCenter == null ? travelBody.Radius : 0.0);
                    if (!one) near = Math.Min(near, (cam - Po).magnitude - departBody.Radius);
                    else if (travelCenter != null) near = Math.Min(near, (cam - Po).magnitude - departBody.Radius);
                    near = Math.Max(1.0, near);
                    Vector3 fwd = rot * Vector3.forward;
                    double craftD = fromCraft ? Math.Max(craft0, Math.Min(20.0 * craft0, (cam - anchor).magnitude)) : craft0;
                    if (i == 0) lam[i] = 0.0;
                    else
                    {
                        double step = Math.Abs(Math.Log(near / prevNear))
                                      + Vector3.Angle(prevFwd, fwd) * Math.PI / 180.0
                                      + Math.Abs(Math.Log(tanV / prevTan))
                                      + Math.Abs(Math.Log(craftD / prevCraft));
                        lam[i] = lam[i - 1] + step;
                    }
                    prevCam = cam; prevFwd = fwd; prevTan = tanV; prevNear = near; prevCraft = craftD;
                }
                double L = lam[n - 1];
                double V = Math.Max(0.1, S.flightMaxRate), A = Math.Max(0.05, S.flightMaxAccel);
                double Ta = V * Math.PI / (2.0 * A);
                if (L < V * Ta) { V = Math.Sqrt(2.0 * A * L / Math.PI); Ta = V * Math.PI / (2.0 * A); }
                double Tc = V > 0.0 ? Math.Max(0.0, (L - V * Ta) / V) : 0.0;
                double Tp = 2.0 * Ta + Tc;
                if (L < 1e-6 || Tp < 1e-3) return;
                flightLam = lam;
                flightLen = L; flightPeak = V; flightRamp = Ta; flightProfileT = Tp;
                // never quicker than before, never longer than departMaxSeconds (a capped trip runs
                // the same profile a little faster)
                // A flight is never shorter than departSeconds (or the opening turn, which runs on
                // its own clock alongside it) and never longer than departMaxSeconds; a direct
                // flight also covers part of the zoom in that otherwise follows a load.
                double floor = Math.Max(S.departSeconds, S.departTurnSeconds);
                double cap = S.departMaxSeconds + (directFlight ? 0.5 * S.zoomInSeconds : 0.0);
                double T = Math.Min(Math.Max(floor, Tp), Math.Max(floor, cap));
                flightT = T;
                travelSeconds = Math.Max(0.1, T - turnSeconds);
                if (turnSeconds > T - 0.1) { turnSeconds = 0.5 * T; travelSeconds = T - turnSeconds; }
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "flight timing: {0:F1} e-folds of view change, {1:F1} s (was {2:F1} s; peak {3:F2}/s, ramps {4:F1} s{5})",
                    L, T, total0, V * Tp / T, Ta * T / Tp, Tp > T + 0.05 ? ", sped up to fit departMaxSeconds" : "")
                    + (directFlight ? ", direct to the craft" : ""));
            }
            catch (Exception e) { flightLam = null; Log.Warn("flight timing: " + e.Message); }
        }

        /// <summary>The title card during the flight: it fades in over the last part of the zoom, so
        /// the destination is named as it arrives (the load itself is often much shorter).</summary>
        private OverlayFrame DepartCard(Vector3d cam, Quaternion rot, double tanV)
        {
            double sT = t <= turnSeconds ? 0.0 : Math.Min(1.0, (t - turnSeconds) / travelSeconds);
            var f = new OverlayFrame
            {
                Bars = (float)(t / 1.2),
                LowerThird = lowerThird,
                TitleAlpha = Mathf.Clamp01((float)((sT - 0.55) / 0.2)),
                DetailAlpha = Mathf.Clamp01((float)((sT - 0.65) / 0.2)),
                Line = Mathf.Clamp01((float)((sT - 0.5) / 0.3)),
            };
            if (directFlight)
            {
                // flying straight to the craft: its name, details and marker from the start
                f.TitleAlpha = Mathf.Clamp01((float)((t - 0.4) / 0.6));
                f.DetailAlpha = Mathf.Clamp01((float)((t - 0.7) / 0.6));
                f.Line = Mathf.Clamp01((float)((t - 0.3) / 0.6));
            }
            f.MarkerAlpha = f.TitleAlpha;
            if (framedBody != null)
                f.PlanetOnScreen = CameraRig.ProjectSphere(cam, rot, tanV, framedBody.position, framedBody.Radius, out f.Planet, out f.PlanetRadius);
            if (switchVessel != null && S.showVesselMarker)
            {
                f.MarkerOnScreen = CameraRig.ProjectMarker(cam, rot, tanV, switchVessel.GetWorldPos3D(), switchVesselSize,
                                                           switchVessel.mainBody, S.barFraction, out f.Marker, out float fade);
                f.MarkerAlpha *= fade;
            }
            return f;
        }

        private IEnumerator CaptureAtEndOfFrame()
        {
            yield return new WaitForEndOfFrame();
            Freeze(true);
        }

        /// <summary>Freezes the last frame on the overlay and lets the load go.</summary>
        private void Freeze(bool capture)
        {
            if (phase != Phase.Depart && phase != Phase.Capture) return;
            try
            {
                if (capture)
                {
                    Texture2D tex = overlay.TakeSceneCapture() ?? ScreenCapture.CaptureScreenshotAsTexture();
                    var px = tex.GetPixels32();
                    for (int i = 0; i < px.Length; i++) px[i].a = 255;   // the back buffer's alpha is not reliable
                    tex.SetPixels32(px);
                    tex.Apply(false, true);
                    overlay.SetFrozen(tex);
                }
                if (framedBody != null)
                    frozenPlanetOnScreen = CameraRig.ProjectSphere(lastCam, lastRot, lastTanV, framedBody.position, framedBody.Radius,
                                                                   out frozenPlanet, out frozenPlanetRadius);
                cardAtFreeze = DepartCard(lastCam, lastRot, lastTanV);
                Log.Info("frozen; " + overlay.Describe());
                RecordTrackingPose();
                switchVessel = null;   // destroyed with the old scene
                overlay.Apply(LoadingOverlay(0));
            }
            catch (Exception e) { Log.Warn("frame capture: " + e.Message); }
            try { drv.Leave(); } catch { }
            reenableOnFail = null;   // the scene is about to go
            phase = Phase.PendingLoad;
        }

        // ------------------------------------------------------------------ loading

        private OverlayFrame LoadingOverlay(double tl)
        {
            // No push-in: the frozen frame now contains the card, which must stay aligned with
            // the live one drawn over it.
            float z = 1f;
            frozenZoom = z;
            var f = new OverlayFrame
            {
                Bars = 1f,
                FrozenAlpha = 1f,
                FrozenZoom = z,
                LowerThird = lowerThird || !frozenPlanetOnScreen,
                TitleAlpha = Mathf.Max(cardAtFreeze.TitleAlpha, Mathf.Clamp01((float)((tl - 0.3) / 0.8))),
                DetailAlpha = Mathf.Max(cardAtFreeze.DetailAlpha, Mathf.Clamp01((float)((tl - 0.7) / 0.8))),
                MarkerOnScreen = cardAtFreeze.MarkerOnScreen,
                Marker = cardAtFreeze.Marker,
                MarkerAlpha = Mathf.Max(cardAtFreeze.MarkerAlpha, Mathf.Clamp01((float)((tl - 0.3) / 0.8))),
            };
            f.Line = Mathf.Max(cardAtFreeze.Line, Mathf.Clamp01((float)(tl / 1.0)));
            if (frozenPlanetOnScreen)
            {
                f.FrozenPivot = new Vector2(frozenPlanet.x / Screen.width, frozenPlanet.y / Screen.height);
                f.PlanetOnScreen = true;
                f.Planet = frozenPlanet;
                f.PlanetRadius = frozenPlanetRadius * z;
            }
            else f.FrozenPivot = new Vector2(0.5f, 0.5f);
            return f;
        }

        private void LoadingFrame()
        {
            overlay.Apply(LoadingOverlay(t));
            MatchTrackingPose(false);
            if (sceneArrived && !sceneHudHidden)
            {
                sceneHudHidden = true;
                Milestone("scene loaded");
                SuppressMask();
                HideHud();
                // Space Center / Tracking Station: their camera controllers only update while
                // camera controls are unlocked - keep those free so the camera is at its default
                // when the card dissolves (it snapped there at the end before).
                if (targetScene != GameScenes.FLIGHT)
                {
                    InputLockManager.RemoveControlLock(LockId);
                    InputLockManager.SetControlLock(ControlTypes.All & ~(ControlTypes.CAMERACONTROLS | ControlTypes.CAMERAMODES), LockId);
                }
            }
            // The game's loading mask re-shows the canvases on every scene change and again when
            // the vessel is unpacked; keep the HUD off for the whole loading of a new scene.
            KeepHudOff();
            if (sceneArrived) SuppressMask();
            // Start as soon as the scene can be shown (KSP keeps its own loading screen up for a
            // while longer, finishing the load behind it); with live loading off, as before: once
            // KSP's loading screen is gone and the frames are smooth.
            bool go;
            if (S.liveLoading)
            {
                bool usable = sceneArrived && (Usable() || Ready());
                usableFrames = usable ? usableFrames + 1 : 0;
                go = usableFrames >= 5 && smooth >= 3 && !GroundNotReady();
            }
            else
            {
                bool ready = sceneArrived && Ready();
                settle = ready && Time.unscaledDeltaTime < 0.05f ? settle + 1 : 0;
                go = settle >= 20;
            }
            if (t > 120.0) { Log.Warn("scene never looked ready - revealing"); BeginReveal(); return; }
            if (!go || t < S.loadingMinSeconds) return;
            Milestone("scene shown");

            Vessel av = FlightGlobals.ActiveVessel;
            if ((kind == Kind.VesselSwitch || kind == Kind.RevertToLaunch) && av != null && av.id == targetId)
                BeginArrive(av);
            else if (kind == Kind.Launch && av != null && HighLogic.LoadedSceneIsFlight)
                BeginArrive(av);
            else if ((kind == Kind.ToKsc || kind == Kind.SaveLoad || kind == Kind.SpaceCenter || kind == Kind.EditorExit) && HighLogic.LoadedScene == GameScenes.SPACECENTER)
                BeginArriveKsc();
            else
                BeginReveal();
        }

        /// <summary>A switch to a craft on or near the ground: KSP keeps it packed until the terrain
        /// under it is built. Shown before that, the card's shot had holes where the terrain was
        /// not drawn yet (2026-11-26); the zoom waits for the unpacking anyway, so the frozen card
        /// stays until then (at most 10 s after the scene could be shown).</summary>
        private bool GroundNotReady()
        {
            if ((kind != Kind.VesselSwitch && kind != Kind.RevertToLaunch) || targetScene != GameScenes.FLIGHT) return false;
            Vessel av = FlightGlobals.ActiveVessel;
            if (av == null || av.id != targetId || !Shots.SurfaceLike(av)) return false;
            if (!av.packed || HeldByPhysicsHold(av) || Ready()) return false;
            if (groundWaitFrom < 0)
            {
                groundWaitFrom = t;
                Log.Info("the craft is on the ground: the card stays until KSP has built the terrain under it");
            }
            return t - groundWaitFrom <= 10.0;
        }
        private double groundWaitFrom = -1;

        /// <summary>The new scene can be shown and driven (not yet finished loading).</summary>
        private bool Usable()
        {
            switch (targetScene)
            {
                case GameScenes.FLIGHT:
                    Vessel av = FlightGlobals.ActiveVessel;
                    return HighLogic.LoadedSceneIsFlight && FlightGlobals.ready && av != null && av.loaded
                           && FlightCamera.fetch != null && FlightCamera.fetch.GetPivot() != null;
                case GameScenes.SPACECENTER:
                    {
                        if (HighLogic.LoadedScene != GameScenes.SPACECENTER) return false;
                        FlightCamera fc = FlightCamera.fetch;
                        return fc != null && fc.transform.parent != null && fc.transform.parent.name == "CameraTransform"
                               && UnityEngine.Object.FindObjectOfType<SpaceCenterCamera2>() != null;
                    }
                case GameScenes.TRACKSTATION:
                    return HighLogic.LoadedScene == GameScenes.TRACKSTATION && PlanetariumCamera.fetch != null
                           && PlanetariumCamera.fetch.target != null;
                case GameScenes.EDITOR:
                    return HighLogic.LoadedScene == GameScenes.EDITOR && EditorLogic.fetch != null;
                default:
                    return HighLogic.LoadedScene == targetScene;
            }
        }

        private bool Ready()
        {
            if (!MaskHidden()) return false;
            if (targetScene != GameScenes.FLIGHT) return HighLogic.LoadedScene == targetScene;
            return HighLogic.LoadedSceneIsFlight && FlightGlobals.ready && FlightGlobals.ActiveVessel != null
                   && FlightGlobals.ActiveVessel.loaded && FlightCamera.fetch != null && FlightCamera.fetch.GetPivot() != null;
        }

        private static bool MaskHidden()
        {
            try
            {
                var m = MaskInstanceField != null ? MaskInstanceField.GetValue(null) as LoadingBufferMask : null;
                if (m == null || m.camera == null) return true;
                return !m.camera.enabled;
            }
            catch { return true; }
        }

        // ------------------------------------------------------------------ arrive (vessel switch)

        private void BeginArrive(Vessel v)
        {
            FlightCamera fc = FlightCamera.fetch;
            // the camera's frame for this craft now, not after the hand-back: the arrival ends on
            // the camera's own pose in that frame
            string fr = CameraRig.SnapFrame(fc, v);
            if (fr != null) Log.Info("camera frame of reference " + fr + " for " + v.vesselName);
            rig = new CameraRig(S, fc);
            retakes = 0;
            retakeRequested = false;
            // Started while the scene still loads, the game may re-target the camera (focusing the
            // craft): take it back on the next frame, a few times, before giving the shot up.
            rig.TakenAway = () =>
            {
                if (phase == Phase.Arrive && retStart < 0 && retakes < 3) retakeRequested = true;
                else EndArrive("camera retargeted");
            };
            arriveVessel = v;
            arrivePlan = null;
            // a new scene (or a static start): the first frame starts the limiter on its own pose;
            // a direct flight's arrival carries on from the departure's camera
            if (!directArrive) turn.Reset();
            arriveSize = Shots.VesselSize(v);
            CelestialBody b = v.mainBody;
            Vector3d anchor = rig.Anchor(v);
            double sx = 2.0 * S.planetScreenX - 1.0;

            if (directArrive)
            {
                // the rest of the departure's move: from where its last frame left the camera
                var from = new CamPose(lastCam - anchor, lastRot, lastTanV);
                estPose = a => from;
            }
            else if (kind == Kind.Launch && baseCarry && BaseCarryPose(v, anchor, out CamPose left))
            {
                estPose = a => left;
            }
            else if (kind == Kind.Launch && launchCarry && LaunchCarryPose(v, anchor, out CamPose carried))
            {
                estPose = a => carried;
            }
            else if (kind == Kind.Launch && DoorPose(v, anchor, out Vector3d dOff, out Quaternion dRot, out Vector3 dRay, out double dTan))
            {
                estPose = a => Shots.ReaimOnVessel(dOff, dRot, dRay, dTan);
            }
            else if (carryValid && carryBody == b)
            {
                Quaternion q = BodyRotation(b);
                Vector3d off = (Vector3d)(q * (Vector3)carryOff);
                Quaternion rot = q * carryRot;
                if (carryAerial)
                {
                    Vector3 ray = carryRay;
                    double tan = carryTanV;
                    estPose = a => Shots.ReaimOnVessel(off, rot, ray, tan);
                }
                else
                {
                    var shot = new Shot { Mode = "carried", Offset = off, Rot = rot, TanV = carryTanV };
                    estPose = a => Shots.Reaim(shot, a, b, sx, shot.TanV);
                }
            }
            else if (Shots.SurfaceLike(v))
            {
                Shots.Aerial(S, anchor, b, v.altitude, out Vector3d off, out Quaternion rot, out Vector3 ray, out double tan);
                estPose = a => Shots.ReaimOnVessel(off, rot, ray, tan);
            }
            else
            {
                Shot shot = ShotSolver.Solve(S, anchor, b, Shots.SunDir(b), arriveSize, CameraRig.Aspect);
                estPose = a => Shots.Reaim(shot, a, b, sx, shot.TanV);
            }
            carryValid = false;
            // Near the ground (launch, landed / flying craft) the terrain is still being built until
            // the craft is unpacked: the card stays up until then. In space it starts at once.
            waitUnpack = S.liveLoading && (kind == Kind.Launch || Shots.SurfaceLike(v)) && v.packed;
            if (waitUnpack && HeldByPhysicsHold(v))
            {
                waitUnpack = false;
                Log.Info("the craft is held by PhysicsHold - not waiting for it to unpack");
            }

            // The departure's card already named this craft: keep its text. A different text here
            // (a launch's "Launch Pad" against "Standing by to launch") showed both at once while
            // the frozen frame - a copy of the departure's card - dissolved over the new one.
            if (titleText != v.vesselName || string.IsNullOrEmpty(detailText))
            {
                titleText = v.vesselName;
                detailText = SwitchDetails(v);
            }
            overlay.SetTexts(titleText, detailText);
            Log.Info("arriving on " + v.vesselName + "; " + overlay.Describe());

            InputLockManager.SetControlLock(ControlTypes.CAMERACONTROLS | ControlTypes.CAMERAMODES | ControlTypes.STAGING | ControlTypes.PAUSE, LockId);
            HideHud();
            rig.Take();
            HideOrbits();
            t = 0;
            retStart = -1;
            liveAt = waitUnpack ? -1 : 0;
            unpackLogged = !v.packed;
            phase = Phase.Arrive;
            if (directArrive) StartDirectReturn(v, anchor);
            ArriveApply(true);
        }

        private double directClock;
        // KSP's world frame when retFrom was planned (Planetarium.Rotation). A switch between a
        // craft in a rotating frame (landed, or low) and one that is not turns every world
        // position about the old planet a frame or two later; the arrival path turns with it.
        private QuaternionD retFromFrame;
        private bool retFromFrameSet;
        // KSP re-shows some mods' windows when the scene's toolbar comes up (Kerbalism); hidden
        // again on the next frame while a transition keeps the UI hidden.
        private bool rehideUi;

        /// <summary>The arrival of a direct flight: the zoom from the planet shot to the craft's own
        /// camera view, on the departure's clock (same profile, no stop). The flight camera is set
        /// to end where the planning aimed: the fitting distance, looking along the way in.</summary>
        private void StartDirectReturn(Vessel v, Vector3d anchor)
        {
            t = directClock;
            liveAt = 0;
            waitUnpack = false;
            retFrom = estPose(anchor);
            RebaseRetFrom();
            directU0 = Math.Min(0.999, lastU);
            try
            {
                FlightCamera fc = rig.Fc;
                double size = Shots.VesselSize(v);
                arriveSize = size;
                fc.SetDistanceImmediate((float)FitDistance(fc, size, rig.OrigFov));
            }
            catch (Exception e) { Log.Warn("camera distance not set: " + e.Message); }
            if (S.keepShotAngle) AimHomeAlongShot(anchor, retFrom);
            CelestialBody b = v.mainBody;
            arrivePlan = Paths.Make(retFrom, rig.Home(), anchor, b.position, b.Radius);
            retStart = t;
            retDur = Math.Max(0.1, turnSeconds + travelSeconds - t);
            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "zooming straight in: {0:F1} s to the craft's view ({1:F0} m){2}", retDur, rig.Fc.Distance,
                arrivePlan != null ? ", around " + b.bodyName : ""));
        }

        /// <summary>Turns retFrom (a pose relative to the craft, in world axes) with KSP's world frame
        /// when that has turned since it was planned: the rotating frame of a landed or low craft
        /// switched off (or on) at an in-place switch. Without it the camera jumped (Explorer I on
        /// the Mun -> Datalink II in Kerbin orbit, 2026-11-26).</summary>
        private void RebaseRetFrom()
        {
            if (!retFromFrameSet) return;
            try
            {
                QuaternionD now = Planetarium.Rotation;
                QuaternionD c = now * QuaternionD.Inverse(retFromFrame);
                double ang = Quaternion.Angle(Quaternion.identity, (Quaternion)c);
                if (ang < 1e-4) return;
                retFrom = new CamPose(c * retFrom.Off, (Quaternion)c * retFrom.Rot, retFrom.TanV);
                retFromFrame = now;
                if (ang > 0.01)
                    Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "KSP's world frame turned {0:F2} deg after the switch (rotating frame {1}) - the arrival path turned with it",
                        ang, FlightGlobals.RefFrameIsRotating ? "on" : "off"));
            }
            catch { retFromFrameSet = false; }
        }

        /// <summary>The distance FlightCamera backs off to on a vessel switch (AdjustDistanceToFit).</summary>
        private static double FitDistance(FlightCamera fc, double size, float fov)
        {
            double fit = size * 0.5 / Math.Tan(fov * 0.5 * Math.PI / 180.0) * fc.vesselSwitchBackoffFOVFactor + fc.vesselSwitchBackoffPadding;
            return Math.Max(fc.minDistance, Math.Min(fc.maxDistance, Math.Max(fit, fc.startDistance)));
        }

        /// <summary>The direct flight's end, relative to the target: KSP's vessel-switch distance,
        /// looking at the craft from the way the camera comes in, lifted to at least 15 degrees
        /// above the craft's horizon (its planet below it in the view, never in the way).</summary>
        private void PlanDirect(Vector3d startCam)
        {
            Vector3d tp = switchVessel.GetWorldPos3D();
            Vector3d bp = travelBody.position;
            Vector3d upT = (tp - bp).normalized;
            Vector3d dirS = startCam - tp;
            dirS = dirS.sqrMagnitude > 1.0 ? dirS.normalized : upT;
            Vector3d dirE = AboveHorizon(dirS, upT, 15.0);
            FlightCamera fc = FlightCamera.fetch;
            float fov = drv is CameraRig cr ? cr.OrigFov : fc.FieldOfView;
            double d = FitDistance(fc, switchVesselSize, fov);
            directEnd = new CamPose(dirE * d, ShotSolver.AimAnyRay(-dirE, new Vector3d(0, 0, 1), upT),
                                    Math.Tan(fov * 0.5 * Math.PI / 180.0));
            double rt = (tp - bp).magnitude;
            directSwitchDist = Math.Max(100000.0, 2.5 * rt);   // switch while this far out
            directDirDist = 2.0 * directSwitchDist;            // the swing above the horizon done by here
        }

        private static Vector3d AboveHorizon(Vector3d d, Vector3d up, double minDeg)
        {
            double a = minDeg * Math.PI / 180.0;
            double k = Vector3d.Dot(d, up);
            if (k >= Math.Sin(a)) return d;
            Vector3d h = d - up * k;
            h = h.sqrMagnitude > 1e-12 ? h.normalized : (Vector3d)ShotSolver.Perp(up).normalized;
            return (h * Math.Cos(a) + up * Math.Sin(a)).normalized;
        }

        /// <summary>How far the direct flight's direction around the craft has turned at a distance:
        /// done by directDirDist (well before the craft's planet could be in the way); a flight that
        /// starts closer than that turns along its whole zoom.</summary>
        private double DirectDirWeight(double dist, double dm, double de)
        {
            double l = Math.Log(Math.Max(1.0, dist)), lm = Math.Log(Math.Max(1.0, dm)), le = Math.Log(Math.Max(1.0, de));
            double lw = Math.Log(Math.Max(1.0, directDirDist));
            // from further out than directDirDist the swing is done by then (and at least an e-fold
            // in); only a flight starting closer turns along its whole zoom. Before, a start inside
            // 1.5 x directDirDist turned along the whole zoom: a craft orbiting the Sun was still
            // approached through the Sun at the switch, then swung around it looking at the Sun
            double x = dm > directDirDist ? (lm - l) / Math.Max(1e-6, lm - Math.Min(lw, lm - 1.0)) : (lm - l) / Math.Max(1e-6, lm - le);
            x = Math.Max(0.0, Math.Min(1.0, x));
            return x * x * (3.0 - 2.0 * x);
        }

        /// <summary>Where on the path (u) the craft is loaded and switched to: the first point within
        /// directSwitchDist of it (0 = at once, when the flight starts that close).</summary>
        private void FindDirectSwitch(Vector3d anchor)
        {
            directSwitchU = 1.0;
            Vector3d tp = switchVessel.GetWorldPos3D();
            const int n = 400;
            // Not while the climb is still under way, nor with the craft's planet in the way: the
            // arrival re-plans from the switch pose, and a switch low over the pad (a craft in orbit
            // is within the switch distance at once) swung it "around the planet" looking at its
            // centre instead of finishing the climb and the zoom (pad -> Kerbin orbit, 2026-11-28)
            double uFree = 0.0;
            if (riseRequired)
            {
                double uMid = flightUMid;
                uFree = uMid + 0.3 * Math.Min(uMid, 1.0 - uMid);
            }
            Vector3d bp = travelBody.position;
            double rb = travelBody.Radius * 1.005;
            string why = "";
            for (int i = 0; i <= n; i++)
            {
                double u = (double)i / n;
                DepartPoseAt(u, anchor, out Vector3d cam, out _, out _, out _);
                if ((cam - tp).magnitude > directSwitchDist) continue;
                if (u < uFree) { why = ", after the climb"; continue; }
                if (u < 1.0 && Paths.Blocked(cam, tp, bp, rb)) { why = ", once the craft is in view"; continue; }
                directSwitchU = u;
                break;
            }
            // Not before the opening turn has the camera facing the craft: the arrival flies on
            // along the view it is handed, so a switch at once (a craft orbiting the Sun, whose
            // switch distance is millions of km) kept the old shot's direction for the whole flight.
            double T = turnSeconds + travelSeconds;
            double turnEnd = S.departTurnSeconds + 0.2;
            if (T > turnEnd + 1.0)
                directSwitchU = Math.Max(directSwitchU, FlightU(turnEnd));
            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "direct to the craft: switch {0:F0} km out at {1:F1} s of {2:F1} s{4}, ending {3:F0} m away",
                directSwitchDist / 1000.0, TimeAtU(directSwitchU), turnSeconds + travelSeconds, directEnd.Off.magnitude, why));
        }

        /// <summary>The camera's offset from the craft's planet, from the craft's own orbit (or its
        /// surface position) - not from the planet's world position, which is briefly off by the
        /// origin shift in the frame a craft becomes active.</summary>
        private void SetScaledFix(Vessel v, Vector3d cam)
        {
            scaledFixOn = false;
            try
            {
                CelestialBody b = v != null ? v.mainBody : null;
                if (b == null || b.scaledBody == null) return;
                if (scaledFixBroken) return;
                Vector3d rel;
                if (v.LandedOrSplashed || v.situation == Vessel.Situations.PRELAUNCH || v.orbit == null || FlightGlobals.RefFrameIsRotating)
                    // in world axes (GetRelSurfacePosition alone is in the body's own frame: a
                    // landed craft came out one planet radius off and switched this off)
                    rel = b.GetWorldSurfacePosition(v.latitude, v.longitude, v.altitude) - b.position;
                else
                    rel = v.orbit.pos.xzy;
                // Safety net: this must agree with the world positions except in the odd frame of an
                // origin shift. Apart for several frames in a row = the formula is wrong here: off.
                Vector3d world = v.GetWorldPos3D() - b.position;
                double apart = (rel - world).magnitude;
                if (apart > 1000.0 + 0.002 * world.magnitude)
                {
                    scaledFixApartRun++;
                    if (scaledFixApartRun == 1)
                        Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "scaled camera: {0} is {1:F0} km from where {2}'s orbit puts it this frame - placed by the orbit",
                            b.bodyName, apart / 1000.0, v.vesselName));
                    if (scaledFixApartRun >= 5)
                    {
                        scaledFixBroken = true;
                        Log.Warn(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "scaled camera: the craft's orbit and the world positions stay {0:F0} km apart - placement by the orbit switched off",
                            apart / 1000.0));
                        return;
                    }
                }
                else scaledFixApartRun = 0;
                scaledFixBody = b;
                scaledFixRel = rel + (cam - v.GetWorldPos3D());
                scaledFixOn = true;
                if (!scaledFixHooked) { Camera.onPreCull += ScaledFixPreCull; scaledFixHooked = true; }
            }
            catch { scaledFixOn = false; }
        }

        private static void ScaledFixPreCull(Camera c)
        {
            Transitions tr = instance;
            if (tr == null || !tr.scaledFixOn || (tr.phase != Phase.Arrive && tr.phase != Phase.Depart && tr.phase != Phase.Capture)) return;
            ScaledCamera sc = ScaledCamera.Instance;
            if (sc == null || c != sc.cam || tr.scaledFixBody == null || tr.scaledFixBody.scaledBody == null) return;
            try
            {
                sc.transform.position = (Vector3)((Vector3d)tr.scaledFixBody.scaledBody.transform.position
                                                  + tr.scaledFixRel * ScaledSpace.InverseScaleFactor);
            }
            catch { tr.scaledFixOn = false; }
        }

        private void StartSwitchProbe()
        {
            probeStarted = true;
            probeLeft = 15;
            probeFrame = 0;
            probeHasPrev = false;
            if (!probeHooked) { Camera.onPreCull += ProbePreCull; probeHooked = true; }
        }

        /// <summary>Runs as the scaled-space camera starts rendering: positions are final for the frame.</summary>
        private static void ProbePreCull(Camera c)
        {
            Transitions tr = instance;
            if (tr == null) return;
            bool frames = tr.S.frameProbe && (tr.phase == Phase.Depart || tr.phase == Phase.Arrive || tr.phase == Phase.ArriveKsc);
            if (frames && tr.phase == Phase.Depart && tr.scaledFixOn && tr.scaledFixBody != null)
                tr.frameAnchor = tr.scaledFixBody.bodyName;
            if (tr.probeLeft <= 0 && !frames) return;
            ScaledCamera sc = ScaledCamera.Instance;
            if (sc == null || c != sc.cam) return;
            if (tr.probeLeft > 0)
            {
                try { tr.ProbeLog(sc); }
                catch (Exception e) { tr.probeLeft = 0; Log.Warn("switch probe: " + e.Message); }
            }
            if (frames)
            {
                try { tr.FrameLog(sc); }
                catch (Exception e) { Log.Warn("frame probe: " + e.Message); }
            }
        }

        /// <summary>One frame of the frame probe. The planet is the one the move is about: the
        /// arrival craft's, else the flight's destination planet. "px" is where the scaled camera
        /// draws it; "local/scaled" how far apart its direction is in local and scaled space.</summary>
        private void FrameLog(ScaledCamera sc)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            Camera main = Camera.main;
            Vessel tv = arriveVessel != null ? arriveVessel : (inSceneTarget != null ? inSceneTarget : switchVessel);
            CelestialBody b = phase == Phase.Arrive && tv != null ? tv.mainBody
                            : travelBody != null ? travelBody : FlightGlobals.currentMainBody;
            Vector3d lp = main != null ? (Vector3d)main.transform.position : Vector3d.zero;
            Quaternion lr = main != null ? main.transform.rotation : sc.transform.rotation;
            if (phase == Phase.Depart || phase == Phase.Capture) lp = lastCam;   // the pose as planned (double), not its float copy
            string planet = "no planet";
            Vector3 px = Vector3.zero;
            bool havePx = false;
            if (b != null && b.scaledBody != null)
            {
                Vector3 sp = sc.transform.position;
                px = sc.cam.WorldToScreenPoint(b.scaledBody.transform.position);
                havePx = true;
                double err = main != null ? AngleDeg(b.position - lp, (Vector3d)b.scaledBody.transform.position - (Vector3d)sp) : -1.0;
                double dpx = frameHasPrev ? (Vector2.Distance(new Vector2(px.x, px.y), new Vector2(framePrevPx.x, framePrevPx.y))) : 0.0;
                planet = string.Format(inv, "{0} at ({1:F1}, {2:F1}) px{3}, moved {4:F1} px, local/scaled {5:F3} deg, {6:F0} km away",
                    b.bodyName, px.x, px.y, px.z < 0 ? " (behind)" : "", dpx, err, (b.position - lp).magnitude / 1000.0);
            }
            double turn = frameHasPrev ? Quaternion.Angle(framePrevRot, lr) : 0.0;
            double moved = frameHasPrev ? (lp - framePrevCam).magnitude : 0.0;
            // the target craft and the departure planet's surface, from the camera; the turn limiter
            string extra = "";
            try
            {
                if (tv != null) extra += string.Format(inv, ", craft {0:F2} km", (tv.GetWorldPos3D() - lp).magnitude / 1000.0);
                if (departBody != null) extra += string.Format(inv, ", {0:F2} km above {1}", ((lp - departBody.position).magnitude - departBody.Radius) / 1000.0, departBody.bodyName);
                extra += string.Format(inv, ", turn limiter {0} gap {1:F2} deg, turnW {2:F3}", this.turn.Engaged ? "smoothing" : "follows", this.turn.Gap, turnW);
            }
            catch { }
            Log.Info(string.Format(inv,
                "frame {0}: {1}, dt {2:F3} s, t {3:F3}, u {4:F4}, camera turned {5:F3} deg, moved {6:F0} m, {7}, camera {8:F0} km from the origin{9}{10}",
                frameN, phase, Time.unscaledDeltaTime, t, phase == Phase.Depart ? FlightU(t) : -1.0, turn, moved, planet, lp.magnitude / 1000.0,
                phase == Phase.Depart && scaledFixOn && frameAnchor != null ? ", scaled camera placed from " + frameAnchor : "", extra));
            frameN++;
            framePrevRot = lr;
            framePrevCam = lp;
            if (havePx) framePrevPx = px;
            frameHasPrev = true;
        }

        private static double AngleDeg(Vector3d a, Vector3d b)
        {
            double la = a.magnitude, lb = b.magnitude;
            if (la < 1e-12 || lb < 1e-12) return -1.0;
            return Math.Acos(Math.Max(-1.0, Math.Min(1.0, Vector3d.Dot(a, b) / (la * lb)))) * 180.0 / Math.PI;
        }

        private void ProbeLog(ScaledCamera sc)
        {
            probeLeft--;
            FlightCamera fc = FlightCamera.fetch;
            if (fc == null) return;
            Transform lc = fc.transform;
            Vessel tv = arriveVessel != null ? arriveVessel : (inSceneTarget != null ? inSceneTarget : switchVessel);
            CelestialBody b = tv != null ? tv.mainBody : travelBody;
            Vector3d lp = lc.position;
            Quaternion lr = lc.rotation;
            Vector3d sp = sc.transform.position;
            Quaternion sr = sc.transform.rotation;
            double turn = probeHasPrev ? Quaternion.Angle(probePrevRot, lr) : 0.0;
            double camsApart = Quaternion.Angle(lr, sr);
            double planetErr = -1.0;
            bool terrain = false;
            double drawnErr = -1.0;
            if (b != null)
            {
                if (b.scaledBody != null)
                {
                    planetErr = AngleDeg(b.position - lp, (Vector3d)b.scaledBody.transform.position - sp);
                    if (scaledFixOn && ReferenceEquals(b, scaledFixBody))
                        drawnErr = AngleDeg(-scaledFixRel, (Vector3d)b.scaledBody.transform.position - sp);
                }
                terrain = b.pqsController != null && b.pqsController.isActive;
            }
            double craftOff = -1.0, craftKm = -1.0;
            if (tv != null)
            {
                Vector3d to = tv.GetWorldPos3D() - lp;
                craftOff = AngleDeg((Vector3d)(lr * Vector3.forward), to);
                craftKm = to.magnitude / 1000.0;
            }
            Vessel av = FlightGlobals.ActiveVessel;
            double originM = av != null ? ((Vector3d)av.transform.position).magnitude : -1.0;
            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "switch probe {0}: {1}, frame dt {2:F3} s, u {3:F4}, view turned {4:F2} deg, local/scaled cameras {5:F2} deg apart, "
                + "{6} {7:F3} deg apart in local / scaled space ({14:F3} deg from where the craft's orbit puts it), terrain {8}, craft {9:F1} deg from centre {10:F0} km away, "
                + "active craft {11} {12:F0} m from the origin, rotating frame {13}",
                probeFrame, phase, Time.unscaledDeltaTime, FlightU(t), turn, camsApart,
                b != null ? b.bodyName : "?", planetErr, terrain ? "on" : "off", craftOff, craftKm,
                av != null ? av.vesselName : "?", originM, FlightGlobals.RefFrameIsRotating, drawnErr));
            probePrevRot = lr;
            probeHasPrev = true;
            probeFrame++;
        }

        /// <summary>Flight time at path position u (the inverse of FlightU).</summary>
        private double TimeAtU(double u)
        {
            double T = turnSeconds + travelSeconds;
            double lo = 0.0, hi = T;
            for (int i = 0; i < 40; i++) { double m = 0.5 * (lo + hi); if (FlightU(m) < u) lo = m; else hi = m; }
            return hi;
        }

        /// <summary>The PhysicsHold mod is installed and its hold is on for this craft: it stays
        /// packed for as long as the hold is on, so there is no unpacking to wait for.</summary>
        private static bool HeldByPhysicsHold(Vessel v)
        {
            try
            {
                Component hold = v.GetComponent("VesselPhysicsHold");
                if (hold == null) return false;
                FieldInfo held = hold.GetType().GetField("physicsHold");
                return held != null && (bool)held.GetValue(hold);
            }
            catch { return false; }
        }

        private void ArriveStep()
        {
            t += Tick();
            Vessel v = arriveVessel;
            if (v == null || FlightGlobals.ActiveVessel != v || rig.Fc != FlightCamera.fetch) { EndArrive("vessel or camera gone"); return; }
            if (MapView.MapIsEnabled || (CameraManager.Instance != null && CameraManager.Instance.currentCameraMode != CameraManager.CameraMode.Flight))
            { EndArrive("camera mode changed"); return; }

            // the loading mask has already shown its UI once; keep the HUD off for the whole zoom
            KeepHudOff();
            if (retakeRequested)
            {
                retakeRequested = false;
                retakes++;
                rig.Retake();
                Log.Info("the game re-targeted the camera while loading - taken back (" + retakes + ")");
            }

            if (!unpackLogged && !v.packed) { unpackLogged = true; Milestone("craft unpacked"); }
            if (liveAt < 0 && (!v.packed || t > 60.0))
            {
                liveAt = t;
                if (v.packed) Log.Warn("craft still packed after 60 s - showing it anyway");
            }

            // After the opening shot, the zoom down to the craft is the hand-back itself. While the
            // game still stalls (finishing its load) the shot holds; the zoom starts on smooth frames.
            if (liveAt >= 0 && retStart < 0)
            {
                double live = t - liveAt;
                if (live > 0.5 && (Input.GetKeyDown(S.skipKey) || Input.GetKeyDown(KeyCode.Escape) || Input.GetMouseButtonDown(0)))
                    StartReturn(Math.Min(S.zoomInSeconds, 2.0));
                else if (live >= S.establishSeconds && (smooth >= 3 || live > 45.0 * Speed() || !S.liveLoading))
                {
                    Milestone("zoom in");
                    StartReturn(S.zoomInSeconds);
                }
            }
            if (retStart >= 0 && t >= retStart + retDur && (turn.Settled || t >= retStart + retDur + TurnSettleMax))
            {
                rig.HandBack();
                Cleanup();
                return;
            }
            ArriveApply(true);
        }

        private void StartReturn(double duration)
        {
            Vector3d anchor = rig.Anchor(arriveVessel);
            retFrom = ArrivePose(anchor);
            if (kind != Kind.Launch && S.keepShotAngle) AimHomeAlongShot(anchor, retFrom);
            CelestialBody b = arriveVessel.mainBody;
            arrivePlan = Paths.Make(retFrom, rig.Home(), anchor, b.position, b.Radius);
            if (arrivePlan != null)
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "the craft is behind {0}: zooming around it (in view at {1:F0} % of the zoom)", b.bodyName, arrivePlan.Sw * 100.0));
            retStart = t;
            retDur = duration;
            arrivePace = null;
            // the normal zoom (not one cut short by a key): paced like the departures
            if (Math.Abs(duration - S.zoomInSeconds) < 1e-6)
            {
                CamPose home = rig.Home();
                CamPose from0 = retFrom;
                Paths.Plan plan = arrivePlan;
                Vector3d bp = b.position;
                double R = b.Radius;
                arrivePace = Pace.Build((double x, out Vector3d c, out Quaternion r, out double tn) =>
                {
                    CamPose q = plan != null ? Paths.Around(from0, home, anchor, bp, R, x, plan, ZoomTo) : ZoomTo(from0, home, x);
                    c = anchor + q.Off; r = q.Rot; tn = q.TanV;
                }, c => Math.Min((c - anchor).magnitude, (c - bp).magnitude - R),
                    S.flightMaxRate, S.flightMaxAccel, 0.6 * S.zoomInSeconds, 2.0 * S.zoomInSeconds);
                if (arrivePace != null)
                {
                    retDur = arrivePace.T;
                    Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "zoom in paced: {0:F1} e-folds of view change, {1:F1} s", arrivePace.EFolds, retDur));
                }
            }
        }

        private Pace arrivePace, kscPace;

        /// <summary>Path position of the zoom after a load at the current time.</summary>
        private double ReturnS(Pace pace)
        {
            if (retStart < 0) return 0.0;
            if (pace != null) return pace.U(t - retStart);
            return Overlay.Ease((float)((t - retStart) / retDur));
        }

        /// <summary>
        /// The zoom ends on FlightCamera's own resume pose (heading / pitch around the craft in its
        /// frame of reference), which KSP sets on the scene load with no regard to the opening shot -
        /// a different side of the craft made the zoom swing around it. Here that heading and pitch
        /// are set to look at the craft from where the opening shot looks at it, so the zoom is
        /// (almost) a straight push in. Pitch within FlightCamera's own limits; landed / flying
        /// craft (the aerial shot looks down on them) end at most ~35 degrees from above.
        /// </summary>
        private void AimHomeAlongShot(Vector3d anchor, CamPose shot)
        {
            try
            {
                FlightCamera fc = rig.Fc;
                Vector3d look = -shot.Off;
                if (fc == null || look.sqrMagnitude < 1e-6) return;
                Quaternion frame = FlightGlobals.GetFoR(fc.FoRMode);
                Vector3 local = Quaternion.Inverse(frame) * (Vector3)look.normalized;
                float hdg = Mathf.Atan2(local.x, local.z);
                float pitch = Mathf.Asin(Mathf.Clamp(-local.y, -1f, 1f));
                if (Shots.SurfaceLike(arriveVessel)) pitch = Mathf.Min(pitch, 0.6f);
                pitch = Mathf.Clamp(pitch, fc.minPitch, fc.maxPitch);
                float h0 = fc.camHdg, p0 = fc.camPitch;
                FlightCamera.CamHdg = hdg;
                FlightCamera.CamPitch = pitch;
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "camera ends looking along the opening shot: heading {0:F0} -> {1:F0} deg, pitch {2:F0} -> {3:F0} deg",
                    h0 * Mathf.Rad2Deg, hdg * Mathf.Rad2Deg, p0 * Mathf.Rad2Deg, pitch * Mathf.Rad2Deg));
            }
            catch (Exception e) { Log.Warn("camera heading not set: " + e.Message); }
        }

        private CamPose ArrivePose(Vector3d anchor)
        {
            if (directArrive && retStart >= 0)
            {
                RebaseRetFrom();
                double u = FlightU(t);
                double sd = Math.Max(0.0, Math.Min(1.0, (u - directU0) / (1.0 - directU0)));
                skyWeight = 1.0 - sd;
                CelestialBody db = arriveVessel.mainBody;
                if (arrivePlan != null)
                    return Paths.Around(retFrom, rig.Home(), anchor, db.position, db.Radius, sd, arrivePlan, ZoomTo);
                return ZoomTo(retFrom, rig.Home(), sd);
            }
            if (retStart < 0)
            {
                skyWeight = 1.0;
                return estPose(anchor);
            }
            double s = ReturnS(arrivePace);
            skyWeight = 1.0 - s;
            if (arrivePlan != null)
            {
                CelestialBody b = arriveVessel.mainBody;
                return Paths.Around(retFrom, rig.Home(), anchor, b.position, b.Radius, s, arrivePlan, ZoomTo);
            }
            return ZoomTo(retFrom, rig.Home(), s);
        }

        /// <summary>
        /// Zoom between two poses around the anchor (log distance + FOV) that keeps the anchor on
        /// screen all the way: from its spot in the first shot to its spot in the second, the view's
        /// up turning from one to the other.
        /// </summary>
        private static CamPose ZoomTo(CamPose from, CamPose to, double s)
        {
            CamPose p = CamPose.Blend(from, to, s);
            Vector3 rayFrom = Quaternion.Inverse(from.Rot) * (Vector3)(-from.Off).normalized;
            if (rayFrom.z < 0.2f) return p;   // the anchor was behind the first shot's camera
            Vector3 rayTo = Quaternion.Inverse(to.Rot) * (Vector3)(-to.Off).normalized;
            Vector3 ray = Vector3.Slerp(rayFrom, rayTo, (float)s).normalized;
            Vector3 up = Vector3.Slerp(from.Rot * Vector3.up, to.Rot * Vector3.up, (float)s);
            Quaternion rot = ShotSolver.AimAnyRay(-p.Off, (Vector3d)ray, (Vector3d)up);
            // the aim's leftover against each end pose (mostly roll), spread over the whole zoom:
            // exact at both ends, no twist in the last 15 % as the shot lands
            Quaternion aimFrom = ShotSolver.AimAnyRay(-from.Off, (Vector3d)rayFrom, (Vector3d)(from.Rot * Vector3.up));
            Quaternion aimTo = ShotSolver.AimAnyRay(-to.Off, (Vector3d)rayTo, (Vector3d)(to.Rot * Vector3.up));
            Quaternion resFrom = from.Rot * Quaternion.Inverse(aimFrom), resTo = to.Rot * Quaternion.Inverse(aimTo);
            rot = Quaternion.Slerp(resFrom, resTo, (float)Smooth01(s)) * rot;
            return new CamPose(p.Off, rot, p.TanV);
        }

        private void ArriveApply(bool withOverlay)
        {
            Vessel v = arriveVessel;
            Vector3d anchor = rig.Anchor(v);
            CamPose p = ArrivePose(anchor);
            Vector3d cam = CameraRig.ClampAltitude(anchor + p.Off, anchor, v.mainBody);
            // An in-place switch arrives on a craft in space: its planet stays the distant model
            // while the camera is above the terrain altitude (as in flight by the camera), from the
            // switch frame on - the terrain switched on far out drew a one-frame jump at the switch.
            if (directArrive) KscTerrainSwitch(v.mainBody, cam);
            SetScaledFix(v, cam);
            // stay above the ground while the zoom lands (the hand-back pose stays exact); the
            // floor only engages when the camera is close to the terrain - aerial shots (well
            // above it) go through untouched
            double s = ReturnS(arrivePace);
            if (s < 1.0 && v.mainBody != null)
            {
                double rCam = (cam - v.mainBody.position).magnitude;
                double gNow = GroundRadius(v.mainBody, cam, false);
                if (rCam - gNow < 5000.0) { Vector3d lifted = SoftGround(v.mainBody, cam, 3.0, 6.0); cam = lifted + (cam - lifted) * s; }
            }
            p.Rot = Turn(p.Rot);
            rig.Apply(cam, p.Rot, p.TanV, skyWeight);
            if (!withOverlay) return;

            // text and marker fade early in the zoom, the bars slide out as it lands
            double textEnd = retStart >= 0 ? retStart + Math.Min(1.5, 0.3 * retDur) : double.MaxValue;
            float textOut = (float)((textEnd - t) / 0.6);
            var f = new OverlayFrame
            {
                Bars = retStart >= 0 ? (float)((retStart + retDur - t) / Math.Min(1.2, retDur)) : 1f,
                LowerThird = true,
                FrozenAlpha = liveAt < 0 ? 1f   // the card covers the scene until it may be shown
                            : 1f - Overlay.Ease((float)((t - liveAt) / Mathf.Clamp(S.establishSeconds, 0.4f, 1.2f))),   // quick when the zoom starts at once
                FrozenZoom = 1f,
                FrozenPivot = new Vector2(0.5f, 0.5f),
                TitleAlpha = Mathf.Clamp01(Mathf.Min(1f, textOut)),
                DetailAlpha = Mathf.Clamp01(Mathf.Min(1f, textOut)),
                MarkerAlpha = Mathf.Clamp01(textOut),
            };
            if (directArrive && retStart >= 0)
            {
                // the details stay up all the way in and fade as the camera is handed back
                double end = retStart + retDur;
                float k = Mathf.Clamp01((float)((end - 0.2 - t) / 0.8));
                f.Bars = Mathf.Clamp01((float)((end - t) / 1.2));
                f.TitleAlpha = f.DetailAlpha = f.MarkerAlpha = f.Line = k;
                f.FrozenAlpha = 0f;
            }
            if (S.showVesselMarker)
            {
                f.MarkerOnScreen = CameraRig.ProjectMarker(cam, p.Rot, p.TanV, v.CoMD, arriveSize, v.mainBody, S.barFraction, out f.Marker, out float fade);
                f.MarkerAlpha *= fade;
            }
            overlay.Apply(f);
        }

        private void EndArrive(string why)
        {
            if (phase != Phase.Arrive) return;
            Log.Info("vessel shot ended early: " + why);
            try { rig.HandBack(); } catch { }
            BeginReveal();
        }

        // ------------------------------------------------------------------ arrive (Space Center)

        /// <summary>
        /// The Space Center scene opens on a Kerbin shot (the frozen Tracking Station frame's own
        /// pose, carried across the load, or a fresh one with the Space Center on the visible side)
        /// and zooms down into the view the Space Center camera has set up (it ran, unlocked, while
        /// the card covered the screen). The flight camera is a child of that camera's transform,
        /// at zero offset: put back there at the end, the hand-over has no jump.
        /// </summary>
        private bool kscAerial;
        private Vector3 kscRay;
        private bool kscMenu;   // the opening shot recreates the main menu's view of the home planet

        // The main menu's view of its planet, in that planet's light frame: forward = towards its
        // light (in the equator plane), up = its axis; the camera's offset in planet radii.
        private bool menuViewValid;
        private Vector3 menuCamRel;
        private Quaternion menuRotRel;
        private double menuTan;

        /// <summary>The main menu shows its own planet (stock: a menu Kerbin; Kopernicus: a copy of
        /// the home planet's distant model), turning in place, under its own fixed light. Read at the
        /// freeze: where its camera sits against that planet, in radii, in the frame of the planet's
        /// axis and its light - so the Space Center scene can open on the same view of the real
        /// planet, lit from the same side (the real planet's turn and the Sun are set by the save's
        /// time: the continents differ, the size, place on screen, tilt and lit part do not).</summary>
        private void CaptureMenuView()
        {
            menuViewValid = false;
            try
            {
                MainMenu main = UnityEngine.Object.FindObjectOfType<MainMenu>();
                MainMenuEnvLogic env = main != null ? main.envLogic : null;
                Camera mc = env != null ? env.landscapeCamera : null;
                if (mc == null || env.areas == null) { Log.Info("menu view: no menu camera"); return; }
                CelestialBody home = FlightGlobals.GetHomeBody();
                string hn = home != null ? home.transform.name : "Kerbin";
                Renderer best = null;
                double rMenu = 0.0;
                foreach (GameObject area in env.areas)
                {
                    if (area == null || !area.activeInHierarchy) continue;
                    foreach (Renderer r in area.GetComponentsInChildren<Renderer>(false))
                    {
                        if (r == null || !r.enabled) continue;
                        string n = r.gameObject.name;
                        if (n != hn && n != "Kerbin") continue;
                        Vector3 ex = r.bounds.extents;
                        double e = Math.Max(ex.x, Math.Max(ex.y, ex.z));
                        if (e > rMenu) { rMenu = e; best = r; }
                    }
                }
                if (best == null || rMenu <= 0.0) { Log.Info("menu view: no planet named " + hn + " in the menu scene"); return; }
                Vector3 C = best.bounds.center;
                // the radius from the mesh in its own frame: the world box of a turning planet changes
                // with its turn (2000 and 2121 in two loads; the camera came out too close)
                double rBox = rMenu;
                MeshFilter mf = best.GetComponent<MeshFilter>();
                Mesh mesh = mf != null ? mf.sharedMesh : null;
                if (mesh != null)
                {
                    Vector3 ls = best.transform.lossyScale;
                    Vector3 me = mesh.bounds.extents;
                    double rLocal = Math.Min(Math.Abs(me.x * ls.x), Math.Min(Math.Abs(me.y * ls.y), Math.Abs(me.z * ls.z)));
                    C = best.transform.TransformPoint(mesh.bounds.center);
                    if (mesh.isReadable)
                    {
                        Vector3[] vs = mesh.vertices;
                        double sum = 0.0;
                        Vector3 mc0 = mesh.bounds.center;
                        for (int i = 0; i < vs.Length; i++) sum += (vs[i] - mc0).magnitude;
                        if (vs.Length > 0) rLocal = sum / vs.Length * Math.Abs(ls.x);
                    }
                    if (rLocal > 0.0) rMenu = rLocal;
                    Diag(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "menu view: planet radius {0:G5} from its mesh ({1}), world box {2:G5}, scale ({3:G4}, {4:G4}, {5:G4})",
                        rMenu, mesh.isReadable ? "mean vertex distance" : "local bounds", rBox, ls.x, ls.y, ls.z));
                }
                // the key light: the one lighting the side the camera sees (the menu also has a back
                // light for the rim - taken first, it put the save's planet on its night side)
                Vector3 toCamera = (mc.transform.position - C).normalized;
                Light sun = null;
                double sunScore = 0.0;
                var lights = new System.Text.StringBuilder();
                foreach (Light l in UnityEngine.Object.FindObjectsOfType<Light>())
                {
                    if (l == null || !l.enabled || l.type != LightType.Directional || !l.gameObject.activeInHierarchy) continue;
                    if (l.gameObject.scene != mc.gameObject.scene) continue;
                    if ((l.cullingMask & (1 << best.gameObject.layer)) == 0) continue;
                    double lit = Vector3.Dot(-l.transform.forward, toCamera);
                    double score = l.intensity * Math.Max(0.0, lit);
                    lights.Append(string.Format(System.Globalization.CultureInfo.InvariantCulture, " '{0}' {1:F2} facing {2:F2};", l.gameObject.name, l.intensity, lit));
                    if (score > sunScore) { sunScore = score; sun = l; }
                }
                Diag("menu view: directional lights on the planet:" + lights);
                if (sun == null) { Log.Info("menu view: no light on the planet's camera side"); return; }
                // the axis: the object the menu turns (Rotato turns about its own Y)
                Rotato spin = best.GetComponentInParent<Rotato>();
                Vector3 north = spin != null ? spin.transform.up : best.transform.up;
                Quaternion F = LightFrame(-sun.transform.forward, north);
                Vector3 rel = Quaternion.Inverse(F) * ((mc.transform.position - C) / (float)rMenu);
                double dist = rel.magnitude;
                Vector3 toPlanet = (C - mc.transform.position).normalized;
                double tan = Math.Tan(mc.fieldOfView * 0.5 * Math.PI / 180.0);
                double size = dist > 1.0 ? Math.Tan(Math.Asin(1.0 / dist)) / tan : 1.0;   // planet radius / half the view height
                float facing = Vector3.Dot(mc.transform.forward, toPlanet);
                Vector3 vp = mc.WorldToViewportPoint(C);
                Diag(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "menu view: planet centre at viewport ({0:F3}, {1:F3}), camera aspect {2:F3} (screen {3:F3}), axis from {4}",
                    vp.x, vp.y, mc.aspect, (double)Screen.width / Math.Max(1, Screen.height), spin != null ? "'" + spin.gameObject.name + "' (turning)" : "the renderer"));
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "menu view: planet '{0}' r {1:G4} (layer {2}), light '{3}' {4:F2}, camera {5:F2} radii out, fov {6:F1} deg, planet {7:F2} of the half-height, facing {8:F2}",
                    best.gameObject.name, rMenu, best.gameObject.layer, sun.gameObject.name, sun.intensity, dist, mc.fieldOfView, size, facing));
                // the only honest failure is the camera inside the planet - the view is still
                // carried (it is what the frozen frame shows), even when the planet is small in
                // frame or the camera looks mostly away from it: the arrival re-poses it, and a
                // real menu view beats a fresh solve every time
                if (dist <= 1.05f) { Log.Info("menu view: the camera is inside the planet - the usual shot"); return; }
                if (facing < 0.3f || size < 0.05) Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "menu view: loose framing (planet {0:F2} of the half-height, facing {1:F2}) - still carried", size, facing));
                menuCamRel = rel;
                menuRotRel = Quaternion.Inverse(F) * mc.transform.rotation;
                menuTan = tan;
                menuViewValid = true;
            }
            catch (Exception e) { Log.Warn("menu view: " + e.Message); }
        }

        /// <summary>forward = the light's direction in the equator plane, up = the planet's axis.</summary>
        private static Quaternion LightFrame(Vector3 toLight, Vector3 north)
        {
            north = north.normalized;
            Vector3 f = toLight - north * Vector3.Dot(toLight, north);
            if (f.sqrMagnitude < 1e-8f) f = (Vector3)ShotSolver.Perp((Vector3d)north);
            return Quaternion.LookRotation(f.normalized, north);
        }

        private void BeginArriveKsc()
        {
            qsHold = qsHoldGaveUp = false;
            FlightCamera fc = FlightCamera.fetch;
            Transform ct = fc != null ? fc.transform.parent : null;
            CelestialBody home = FlightGlobals.GetHomeBody();
            if (ct == null || home == null || ScaledCamera.Instance == null) { BeginReveal(); return; }
            // the zoom down starts out in space: the planet's far model, as Parallax shows it in flight
            ParallaxScaled.EnsureLoaded(new[] { home }, "the Space Center arrival");

            kscScc = UnityEngine.Object.FindObjectOfType<SpaceCenterCamera2>();
            kscCt = ct;
            kscHomeTan = Math.Tan(fc.FieldOfView * 0.5 * Math.PI / 180.0);
            // the save card sits in the lower left corner: Kerbin on the right third, clear of it
            kscSx = lowerThird ? 1.0 - 2.0 * S.planetScreenX : 2.0 * S.planetScreenX - 1.0;
            Quaternion q = BodyRotation(home);
            kscAerial = false;
            kscMenu = false;
            Vector3d menuSun = kind == Kind.SaveLoad && menuViewValid ? Shots.SunDir(home) : Vector3d.zero;
            if (menuSun.sqrMagnitude > 0.5)
            {
                // the main menu's view, on the real planet: same distance in radii, same place
                // against its axis and the Sun
                Quaternion F = LightFrame((Vector3)menuSun, q * Vector3.up);
                Vector3d camW = home.position + (Vector3d)(F * menuCamRel) * home.Radius;
                Quaternion rotW = F * menuRotRel;
                Quaternion inv = Quaternion.Inverse(q);
                kscOffB = (Vector3d)(inv * (Vector3)(camW - KscSite(home)));
                kscRotB = inv * rotW;
                kscTan = menuTan;
                kscMenu = true;
                Vector3 q0 = Quaternion.Inverse(rotW) * (Vector3)(home.position - camW).normalized;
                double vx = q0.z > 0.01f ? 0.5 + 0.5 * q0.x / (q0.z * menuTan * CameraRig.Aspect) : double.NaN;
                double vy = q0.z > 0.01f ? 0.5 + 0.5 * q0.y / (q0.z * menuTan) : double.NaN;
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "arriving at the Space Center from the main menu's view: {0:F0} km up, fov {1:F1} deg, planet centre at viewport ({2:F3}, {3:F3})",
                    ((camW - home.position).magnitude - home.Radius) / 1000.0, 2.0 * Math.Atan(menuTan) * 180.0 / Math.PI, vx, vy));
            }
            else if (carryValid && carryBody == home && carryAerial)
            {
                // a short flight from near the Space Center: its aerial view
                kscAerial = true;
                kscOffB = carryOff;
                kscRotB = carryRot;
                kscRay = carryRay;
                kscTan = carryTanV;
            }
            else if (carryValid && carryBody == home && !carryAerial)
            {
                kscOffB = carryOff;
                kscRotB = carryRot;
                kscTan = carryTanV;
            }
            else
            {
                Shot shot = ShotSolver.SolveFar(S, KscSite(home), home, Shots.SunDir(home), CameraRig.Aspect);
                Quaternion inv = Quaternion.Inverse(q);
                kscOffB = (Vector3d)(inv * (Vector3)shot.Offset);
                kscRotB = inv * shot.Rot;
                kscTan = shot.TanV;
            }
            carryValid = false;

            kscPlan = null;
            kscSettledAt = -1;
            kscFromBuilding = false;
            ResetLogRepeats();
            if (kind == Kind.EditorExit)
            {
                try
                {
                    if (FacadePose(exitFacility, home, (Vector3d)ct.position, out FacadeShot fs))
                    {
                        kscFacT = fs.Fac.facilityTransform;
                        kscFacPos = kscFacT.InverseTransformPoint((Vector3)fs.End);
                        kscFacRot = Quaternion.Inverse(kscFacT.rotation) * fs.Rot;
                        kscFacTan = fs.Tan;
                        kscFromBuilding = true;
                        Log.Info("arriving at the Space Center from outside the " + (exitFacility == EditorFacility.SPH ? "SPH" : "VAB") + " (" + fs.Describe + ")");
                    }
                }
                catch (Exception e) { Log.Warn("building view: " + e.Message); }
            }
            kscWarmDoneAt = S.warmUpSeconds > 0f && S.liveLoading ? -1 : 0;
            kscRig = new CameraRig(S, fc) { HandBackOnLeave = false };
            kscRig.TakenAway = () => EndKsc("camera taken");
            InputLockManager.SetControlLock(ControlTypes.All, LockId);   // the Space Center camera holds still
            HideHud();
            kscRig.Take();
            t = 0;
            retStart = -1;
            turn.Reset();
            phase = Phase.ArriveKsc;
            KscPoses(home, out CamPose from, out CamPose to, out Vector3d kAnchor);
            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "arriving at the Space Center from {0:F0} km, ending {1:F0} m above sea level, {2:F0} m from the camera pivot{3}; {4}",
                from.Off.magnitude / 1000.0, (kAnchor + to.Off - home.position).magnitude - home.Radius, to.Off.magnitude,
                sccSyncFailed || SccUpdateTransform == null ? " (camera not placed)" : "", overlay.Describe()));
            KscApply(true);
        }

        /// <summary>Opening shot and hand-over pose, both relative to the Space Center camera's
        /// pivot, from the live transforms (the planet turns under them while game time runs).</summary>
        private void KscPoses(CelestialBody home, out CamPose from, out CamPose to, out Vector3d anchor)
        {
            SyncKscCamera();
            if (kscFromBuilding && kscFacT != null)
            {
                anchor = kscScc != null ? (Vector3d)kscScc.transform.position : (Vector3d)kscCt.position;
                to = new CamPose((Vector3d)kscCt.position - anchor, kscCt.rotation, kscHomeTan);
                from = new CamPose((Vector3d)kscFacT.TransformPoint(kscFacPos) - anchor, kscFacT.rotation * kscFacRot, kscFacTan);
                return;
            }
            anchor = kscScc != null ? (Vector3d)kscScc.transform.position : (Vector3d)kscCt.position;
            to = new CamPose((Vector3d)kscCt.position - anchor, kscCt.rotation, kscHomeTan);
            Quaternion q = BodyRotation(home);
            if (kscMenu)
            {
                // fixed against the planet (no re-aim): the menu's framing
                from = new CamPose(KscSite(home) + (Vector3d)(q * (Vector3)kscOffB) - anchor, q * kscRotB, kscTan);
                return;
            }
            if (kscAerial)
            {
                CamPose pa = Shots.ReaimOnVessel((Vector3d)(q * (Vector3)kscOffB), q * kscRotB, kscRay, kscTan);
                Vector3d st = KscSite(home);
                from = new CamPose(st + pa.Off - anchor, pa.Rot, pa.TanV);
                return;
            }
            var shot = new Shot { Mode = "ksc", Offset = (Vector3d)(q * (Vector3)kscOffB), Rot = q * kscRotB, TanV = kscTan };
            Vector3d site = KscSite(home);
            CamPose start = Shots.Reaim(shot, site, home, kscSx, shot.TanV);
            from = new CamPose(site + start.Off - anchor, start.Rot, start.TanV);
        }

        private static readonly System.Reflection.MethodInfo SccUpdateTransform =
            typeof(SpaceCenterCamera2).GetMethod("UpdateTransform", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        private bool sccSyncFailed;

        /// <summary>
        /// SpaceCenterCamera2 only places its transforms in Update, and Update returns early while
        /// camera controls are locked (our lock during the zoom): its CameraTransform stayed where
        /// the scene put it (at the pivot, near eye level), the zoom ended there, and the camera
        /// snapped to its real pose at the first input. Its own placement is run every frame
        /// instead (no input read; the flight camera is set after it).
        /// </summary>
        private void SyncKscCamera()
        {
            if (kscScc == null || SccUpdateTransform == null || sccSyncFailed) return;
            try { SccUpdateTransform.Invoke(kscScc, null); }
            catch (Exception e) { sccSyncFailed = true; Log.Warn("placing the Space Center camera: " + e.Message); }
        }

        /// <summary>The main menu's buttons are 3D text objects in the menu scene (TextProButton3D),
        /// not HUD canvases, so hiding the HUD left them over the card and in its frozen frame. The
        /// menu scene is about to be destroyed: its buttons, 3D texts and canvases are switched off.</summary>
        private static void HideMenu()
        {
            int n = 0;
            try
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                foreach (GameObject root in scene.GetRootGameObjects())
                {
                    foreach (TextProButton3D b in root.GetComponentsInChildren<TextProButton3D>(true))
                        if (b != null && b.gameObject.activeSelf) { b.gameObject.SetActive(false); n++; }
                    foreach (TMPro.TextMeshPro tx in root.GetComponentsInChildren<TMPro.TextMeshPro>(false))
                        if (tx != null && tx.enabled) { tx.enabled = false; n++; }
                    foreach (Canvas cv in root.GetComponentsInChildren<Canvas>(false))
                        if (cv != null && cv.enabled) { cv.enabled = false; n++; }
                }
            }
            catch (Exception e) { Log.Warn("hiding the menu: " + e.Message); }
            Log.Info("main menu hidden (" + n + " objects)");
        }

        private bool musicWasPlaying, musicLogged;

        private static bool MusicPlaying()
        {
            try
            {
                MusicLogic m = MusicLogic.fetch;
                return m != null && ((m.audio1 != null && m.audio1.isPlaying) || (m.audio2 != null && m.audio2.isPlaying));
            }
            catch { return false; }
        }

        /// <summary>Logs once if the game's music stops while the card is up before the load (it
        /// should play on until the scene switch).</summary>
        private void WatchMusic()
        {
            if (musicLogged || !musicWasPlaying) return;
            if (MusicPlaying()) return;
            musicLogged = true;
            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "the game's music stopped {0:F2} s into the card (time scale {1}, preloaded scene held: {2}, audio listener paused: {3})",
                Time.realtimeSinceStartup - clickAt, Time.timeScale, ScenePreload.Stalling, AudioListener.pause));
        }

        private void KscStep()
        {
            t += Tick();
            if (kscRig == null || kscCt == null || kscRig.Fc != FlightCamera.fetch || HighLogic.LoadedScene != GameScenes.SPACECENTER)
            { EndKsc("camera or scene gone"); return; }
            KeepHudOff();
            double hold = kind == Kind.SaveLoad ? S.saveHoldSeconds : S.establishSeconds;
            // The frozen card stays until the scene has settled (clouds, terrain and textures
            // loaded: KSP's loading screen over, smooth frames, the log quiet); then it dissolves,
            // the shot holds, and the zoom starts.
            // First, under the card, the camera waits at the Space Center's own view until that
            // has settled (terrain, clouds, atmosphere built there: they popped in as the zoom
            // arrived); then it goes out to the planet shot, which settles in turn.
            if (kscWarmDoneAt < 0 && ((t >= S.warmUpSeconds && Settled()) || t > S.settleMaxSeconds * Speed()))
            {
                kscWarmDoneAt = t;
                Milestone(t > S.settleMaxSeconds * Speed() ? "Space Center view still busy, going on" : "Space Center view built");
                HoldTerrainDetail();
            }
            // the planet shot itself needs no settling of its own (the terrain is off up there):
            // the card goes as soon as the Space Center view is built
            if (kscWarmDoneAt >= 0 && kscSettledAt < 0 && !QuickStartHolds())
            {
                kscSettledAt = t;
                Milestone((t > kscWarmDoneAt + S.settleMaxSeconds * Speed() ? "scene still busy, going on" : "scene settled")
                          + (logRepeatsIgnored > 0 ? " (" + logRepeatsIgnored + " repeated log lines not counted)" : ""));
            }
            if (retStart < 0 && t > 0.5 && (Input.GetKeyDown(S.skipKey) || Input.GetKeyDown(KeyCode.Escape) || Input.GetMouseButtonDown(0)))
            { if (kscWarmDoneAt < 0) kscWarmDoneAt = t; if (kscSettledAt < 0) kscSettledAt = t; retStart = t; retDur = Math.Min(S.zoomInSeconds, 2.0); PlanKsc(); }
            else if (retStart < 0 && kscSettledAt >= 0 && t >= kscSettledAt + hold && (smooth >= 3 || t > kscSettledAt + hold + 45.0 * Speed() || !S.liveLoading))
            {
                // the shot holds while the game still stalls finishing its load
                Milestone("zoom down");
                retStart = t;
                retDur = S.zoomInSeconds;
                PlanKsc();
            }
            if (retStart >= 0 && t >= retStart + retDur && (turn.Settled || t >= retStart + retDur + TurnSettleMax))
            {
                ReleaseKsc();
                Cleanup();
                return;
            }
            KscApply(true);
        }

        private void PlanKsc()
        {
            kscPlan = null;
            kscPace = null;
            if (kscFromBuilding) return;   // a short hop over the Space Center
            CelestialBody home = FlightGlobals.GetHomeBody();
            if (home == null || kscCt == null) return;
            KscPoses(home, out CamPose from, out CamPose to, out Vector3d anchor);
            kscPlan = Paths.Make(from, to, anchor, home.position, home.Radius);
            if (kscPlan != null)
                Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "the Space Center is behind {0}: zooming around it (in view at {1:F0} % of the zoom)", home.bodyName, kscPlan.Sw * 100.0));
            // the normal zoom down: paced like the departures
            if (Math.Abs(retDur - S.zoomInSeconds) < 1e-6)
            {
                Paths.Plan plan = kscPlan;
                Vector3d hp = home.position;
                double R = home.Radius;
                kscPace = Pace.Build((double x, out Vector3d c, out Quaternion r, out double tn) =>
                {
                    CamPose q = plan != null ? Paths.Around(from, to, anchor, hp, R, x, plan, ZoomTo) : ZoomTo(from, to, x);
                    c = anchor + q.Off; r = q.Rot; tn = q.TanV;
                }, c => Math.Min((c - anchor).magnitude, (c - hp).magnitude - R),
                    S.flightMaxRate, S.flightMaxAccel, 0.6 * S.zoomInSeconds, 2.0 * S.zoomInSeconds);
                if (kscPace != null)
                {
                    retDur = kscPace.T;
                    Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "zoom down paced: {0:F1} e-folds of view change, {1:F1} s", kscPace.EFolds, retDur));
                }
            }
        }

        private void KscApply(bool withOverlay)
        {
            if (kscRig == null || kscCt == null) return;
            CelestialBody home = FlightGlobals.GetHomeBody();
            if (home == null) return;
            double s = ReturnS(kscPace);
            KscPoses(home, out CamPose from, out CamPose to, out Vector3d anchor);
            CamPose p = kscPlan != null ? Paths.Around(from, to, anchor, home.position, home.Radius, s, kscPlan, ZoomTo)
                                        : ZoomTo(from, to, s);
            Vector3d cam = anchor + p.Off;
            bool warming = kscWarmDoneAt < 0;
            if (warming)
            {
                kscRig.Apply(anchor + to.Off, to.Rot, to.TanV, 0.0);   // hidden by the card
                turn.Reset();   // the first shown frame starts the limiter on its own pose
            }
            else
            {
                p.Rot = Turn(p.Rot);
                if (s < 1.0)
                {
                    // never through the planet or the terrain; lets go at the end (exact hand-over)
                    Vector3d lifted = SoftGround(home, OutsideSphere(cam, home.position, home.Radius + 50.0), 4.0, 8.0);
                    cam = lifted + (cam - lifted) * (s * s);
                }
            }
            if (!warming) kscRig.Apply(cam, p.Rot, p.TanV, 1.0 - s);
            KscTerrainSwitch(home, warming ? anchor + to.Off : cam);
            if (!withOverlay) return;

            double textEnd = retStart >= 0 ? retStart + Math.Min(1.5, 0.3 * retDur) : double.MaxValue;
            float textOut = Mathf.Clamp01((float)((textEnd - t) / 0.6));
            var f = new OverlayFrame
            {
                Bars = retStart >= 0 ? (float)((retStart + retDur - t) / Math.Min(1.2, retDur)) : 1f,
                LowerThird = lowerThird,
                // the frozen frame dissolves into the live shot once the scene has settled
                FrozenAlpha = kscSettledAt < 0 ? 1f : 1f - Overlay.Ease((float)((t - kscSettledAt) / 0.6)),
                FrozenZoom = 1f,
                FrozenPivot = new Vector2(0.5f, 0.5f),
                TitleAlpha = textOut,
                DetailAlpha = textOut,
                Line = textOut,
            };
            if (framedBody != null)
                f.PlanetOnScreen = CameraRig.ProjectSphere(cam, p.Rot, p.TanV, home.position, home.Radius, out f.Planet, out f.PlanetRadius);
            overlay.Apply(f);
        }

        // Space Center -> Tracking Station: the frozen camera, in the planet's own frame
        private bool kscFromBuilding;           // leaving the VAB / SPH: the arrival starts outside the building
        private Transform kscFacT;
        private Vector3 kscFacPos;
        private Quaternion kscFacRot;
        private double kscFacTan;

        private bool tsCarry;
        private Vector3d tsOffB;

        private void RecordTrackingPose()
        {
            tsCarry = false;
            if (kind != Kind.KscToTracking || travelBody == null) return;
            tsOffB = (Vector3d)(Quaternion.Inverse(BodyRotation(travelBody)) * (Vector3)(lastCam - travelBody.position));
            tsCarry = true;
        }

        /// <summary>
        /// The Tracking Station opens exactly on the frozen frame: its camera is set from the frozen
        /// camera position (PlanetariumCamera.SetCamCoordsFromPosition: heading, pitch and distance
        /// around the planet). Predicting its opening from its last heading and distance left the
        /// two views slightly apart. Runs every frame while the card covers the scene.
        /// </summary>
        private void MatchTrackingPose(bool log)
        {
            if (!tsCarry || HighLogic.LoadedScene != GameScenes.TRACKSTATION) return;
            try
            {
                PlanetariumCamera pc = PlanetariumCamera.fetch;
                CelestialBody home = FlightGlobals.GetHomeBody();
                if (pc == null || pc.target == null || home == null || home.scaledBody == null) return;
                if (pc.target.celestialBody != home) return;
                Vector3 rel = BodyRotation(home) * (Vector3)tsOffB;
                Vector3 scaledPos = home.scaledBody.transform.position + rel * ScaledSpace.InverseScaleFactor;
                float h0 = pc.camHdg, p0 = pc.camPitch, d0 = pc.Distance;
                pc.SetCamCoordsFromPosition(scaledPos);
                if (log)
                    Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "the Tracking Station opens on the frozen frame: heading {0:F1} -> {1:F1} deg, pitch {2:F1} -> {3:F1} deg, distance {4:F0} -> {5:F0} km",
                        h0 * Mathf.Rad2Deg, pc.camHdg * Mathf.Rad2Deg, p0 * Mathf.Rad2Deg, pc.camPitch * Mathf.Rad2Deg,
                        d0 * ScaledSpace.ScaleFactor / 1000.0, pc.Distance * ScaledSpace.ScaleFactor / 1000.0));
            }
            catch (Exception e) { tsCarry = false; Log.Warn("matching the Tracking Station view: " + e.Message); }
        }

        /// <summary>Seamless has the home planet's terrain switched off in the Space Center scene
        /// (a far shot there): EVE's cloud update is then run as in flight (HarmonyHook).</summary>
        internal static bool SpaceCenterTerrainOff
        {
            get
            {
                Transitions t = instance;
                return t != null && t.kscPqs != null && !t.kscPqs.isActive;
            }
        }

        /// <summary>
        /// KSP's own terrain switch (PQSMod_CelestialBodyTransform.OnPreUpdate, every frame) must
        /// leave this terrain alone: Seamless has it off in the Space Center scene. With no active
        /// vessel KSP measures the altitude from no target and switched it straight back on, so the
        /// two fought every frame; each switch-on starts the planet's on-demand texture loads again
        /// (Kopernicus), which with JNSQ on Retooled logs a failed texture load every frame and held
        /// the arrival until its 30 s limit (HarmonyHook skips that update while this is true).
        /// </summary>
        internal static bool HoldsTerrainOff(PQS pqs)
        {
            Transitions t = instance;
            if (t == null || pqs == null || !ReferenceEquals(pqs, t.kscPqs) || pqs.isActive) return false;
            if (HighLogic.LoadedScene != GameScenes.SPACECENTER && !(HighLogic.LoadedSceneIsFlight && t.directArrive)) return false;
            t.kscPqsHeld++;
            return true;
        }

        private PQS kscPqs;
        private double kscPqsOffAbove;
        private bool kscPqsLogged;
        private int kscPqsHeld;                 // KSP's terrain updates skipped while it was off

        /// <summary>
        /// In flight the planet's terrain system switches off above its deactivation altitude (by the
        /// higher of the craft and the flight camera: PSystemManager makes the camera every PQS's
        /// secondary target) and Scatterer and EVE draw the atmosphere and clouds in their
        /// from-space mode. The Space Center scene never does that (KSP skips the check without an
        /// active vessel), so far shots there kept the close-up mode: no atmosphere or clouds on the
        /// planet shot, unbuilt terrain on the far side. Every camera move in the Space Center scene
        /// (arrivals and departures) switches the terrain the way flight does, by the camera's
        /// altitude (switching off keeps the built terrain); it is on again before the next scene
        /// loads and whenever a transition ends.
        /// </summary>
        private void KscTerrainSwitch(CelestialBody home, Vector3d cam)
        {
            try
            {
                if (kscPqs != null && home != null && !ReferenceEquals(kscPqs, home.pqsController)) KscTerrainOn(true);   // another planet now
                if (kscPqs == null)
                {
                    kscPqs = home.pqsController;
                    if (kscPqs == null) return;
                    kscPqsOffAbove = 0.0;
                    foreach (var m in kscPqs.GetComponentsInChildren<PQSMod_CelestialBodyTransform>(true))
                        if (m != null && m.deactivateAltitude > 0.0) { kscPqsOffAbove = m.deactivateAltitude; break; }
                    if (kscPqsOffAbove <= 0.0) kscPqsOffAbove = Math.Max(90000.0, 0.25 * home.Radius);
                    kscPqsLogged = false;
                    kscPqsHeld = 0;
                }
                double alt = (cam - home.position).magnitude - home.Radius;
                if (kscPqs.isActive && alt > kscPqsOffAbove * 1.05)
                {
                    kscPqs.DeactivateSphere();
                    if (!kscPqsLogged)
                    {
                        kscPqsLogged = true;
                        Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "{0}'s terrain off above {1:F0} km while the camera is up (atmosphere and clouds from space, as in flight)",
                            home.bodyName, kscPqsOffAbove / 1000.0));
                    }
                }
                else if (!kscPqs.isActive && alt < kscPqsOffAbove)
                    kscPqs.ActivateSphere();
            }
            catch (Exception e) { Log.Warn("terrain switch: " + e.Message); kscPqs = null; }
        }

        private PQS detailPqs;
        private Transform detailPrevTarget;
        private GameObject detailProxy;

        /// <summary>
        /// The terrain's detail stays on the Space Center view built under the card. The terrain
        /// subdivides around its target (the camera): back on during the zoom down at 160 km, it
        /// merged the view built under the card away and rebuilt it on the way down - fast camera
        /// moves also cap its detail level - so the detail popped in on the final approach. Its
        /// target is now a point at the built view (on the planet); the camera stays its secondary
        /// target, which sets how far it reaches (the horizon), so nothing in view is cut off.
        /// </summary>
        private void HoldTerrainDetail()
        {
            ReleaseTerrainDetail();
            try
            {
                CelestialBody home = FlightGlobals.GetHomeBody();
                PQS pqs = home != null ? home.pqsController : null;
                FlightCamera fc = FlightCamera.fetch;
                if (pqs == null || fc == null) return;
                detailProxy = new GameObject("Seamless terrain detail point");
                detailProxy.transform.SetParent(pqs.transform, false);
                detailProxy.transform.position = fc.transform.position;
                detailPrevTarget = pqs.target;
                detailPqs = pqs;
                pqs.SetTarget(detailProxy.transform);
                Diag(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "terrain detail held at the Space Center view ({0:F0} m up)", (fc.transform.position - (Vector3)home.position).magnitude - home.Radius));
            }
            catch (Exception e) { Log.Warn("terrain detail hold: " + e.Message); ReleaseTerrainDetail(); }
        }

        private void ReleaseTerrainDetail()
        {
            try
            {
                if (detailPqs != null)
                {
                    Transform back = FlightCamera.fetch != null ? FlightCamera.fetch.transform : detailPrevTarget;
                    if (back != null) detailPqs.SetTarget(back);
                }
            }
            catch (Exception e) { Log.Warn("terrain detail release: " + e.Message); }
            if (detailProxy != null) UnityEngine.Object.Destroy(detailProxy);
            detailProxy = null;
            detailPqs = null;
            detailPrevTarget = null;
        }

        /// <summary>The terrain is on again whatever happened (the Space Center needs it).</summary>
        private void KscTerrainOn(bool leaving = false)
        {
            ReleaseTerrainDetail();
            // the Space Center needs its terrain; in flight KSP's own check takes over again
            // (the craft in space keeps the distant planet unless it is low enough for terrain) -
            // but only once game time runs, so a transition that ends in flight puts it back on
            // for a craft low enough for it; a scene that is about to load needs nothing
            if (!HighLogic.LoadedSceneIsFlight)
                try { if (kscPqs != null && !kscPqs.isActive) kscPqs.ActivateSphere(); } catch { }
            else if (!leaving)
                try
                {
                    Vessel av = FlightGlobals.ActiveVessel;
                    if (kscPqs != null && !kscPqs.isActive && av != null && av.mainBody != null
                        && ReferenceEquals(av.mainBody.pqsController, kscPqs) && av.altitude < kscPqsOffAbove)
                        kscPqs.ActivateSphere();
                }
                catch { }
            if (kscPqs != null && kscPqsHeld > 0)
                Log.Info("terrain back on (KSP's own terrain update was held off for " + kscPqsHeld + " frames while it was off)");
            kscPqsHeld = 0;
            kscPqs = null;
        }

        /// <summary>Puts the flight camera back under the Space Center camera (zero offset) and
        /// restores its field of view, the scaled camera link and the skybox.</summary>
        private void ReleaseKsc()
        {
            KscTerrainOn();
            CameraRig r = kscRig;
            kscRig = null;
            kscCt = null;
            kscScc = null;
            if (r == null) return;
            try { r.Release(); } catch { }
            try
            {
                if (r.Fc != null && r.Fc.transform.parent != null)
                {
                    r.Fc.transform.localPosition = Vector3.zero;
                    r.Fc.transform.localRotation = Quaternion.identity;
                }
            }
            catch { }
        }

        private void EndKsc(string why)
        {
            if (phase != Phase.ArriveKsc) return;
            Log.Info("Space Center shot ended early: " + why);
            ReleaseKsc();
            Cleanup();
        }

        // ------------------------------------------------------------------ live loading

        private void Milestone(string what)
        {
            float now = Time.realtimeSinceStartup;
            Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0}: {1:F1} s after the load started ({2:F1} s after the click)", what, now - loadAt, now - clickAt));
        }

        /// <summary>KSP's loading screen renders nothing while our card covers the scene. Its camera
        /// stays enabled / disabled on KSP's own schedule, so its end can still be seen.</summary>
        private static void SuppressMask()
        {
            if (maskSuppressed) return;
            try
            {
                var m = MaskInstanceField != null ? MaskInstanceField.GetValue(null) as LoadingBufferMask : null;
                if (m == null || m.camera == null) return;
                maskCam = m.camera;
                maskCull = maskCam.cullingMask;
                maskClear = maskCam.clearFlags;
                maskCam.cullingMask = 0;
                maskCam.clearFlags = CameraClearFlags.Nothing;
                maskSuppressed = true;
            }
            catch (Exception e) { Log.Warn("loading screen: " + e.Message); }
        }

        private static void RestoreMask()
        {
            if (!maskSuppressed) return;
            maskSuppressed = false;
            try
            {
                if (maskCam != null) { maskCam.cullingMask = maskCull; maskCam.clearFlags = maskClear; }
            }
            catch { }
            maskCam = null;
        }

        /// <summary>Once KSP hides its loading screen: put it back to normal, and report when that
        /// was (the time a transition saved against KSP's own loading screen).</summary>
        private void WatchStockMask()
        {
            if (!maskSuppressed && !stockEndPending) return;
            if (phase != Phase.Idle && phase != Phase.Arrive && phase != Phase.ArriveKsc && phase != Phase.Reveal) return;
            bool hidden;
            try { hidden = maskCam == null || !maskCam.enabled; } catch { hidden = true; }
            if (!hidden) return;
            if (stockEndPending || measuring)
                Milestone(measuring ? "KSP's own loading screen ended (transition still running)" : "KSP's own loading screen ended");
            stockEndPending = false;
            RestoreMask();
        }

        // ------------------------------------------------------------------ reveal / cleanup

        private void BeginReveal()
        {
            MatchTrackingPose(true);
            tsCarry = false;
            HideHud();
            // The Tracking Station keeps its orbit lines: they dissolve in with the scene (switched
            // off, they could only pop in at the end).
            if (targetScene != GameScenes.TRACKSTATION) HideOrbits();
            phase = Phase.Reveal;
            t = 0;
        }

        private void RevealFrame()
        {
            if (t < 0.9) KeepHudOff();
            // quick: the scene is ready, the reveal only dissolves the card
            float frozenA = 1f - Overlay.Ease((float)((t - 0.1) / 0.7));
            float textOut = frozenA;   // the frozen frame holds a copy of the card: fade them together
            var f = new OverlayFrame
            {
                Bars = 1f - Overlay.Ease((float)((t - 0.3) / 0.8)),
                FrozenAlpha = frozenA,
                FrozenZoom = frozenZoom,
                LowerThird = lowerThird || !frozenPlanetOnScreen,
                TitleAlpha = Mathf.Clamp01(textOut),
                DetailAlpha = Mathf.Clamp01(textOut),
                Line = Mathf.Clamp01(textOut),
            };
            if (frozenPlanetOnScreen)
            {
                f.FrozenPivot = new Vector2(frozenPlanet.x / Screen.width, frozenPlanet.y / Screen.height);
                f.PlanetOnScreen = true;
                f.Planet = frozenPlanet;
                f.PlanetRadius = frozenPlanetRadius * frozenZoom;
            }
            overlay.Apply(f);
            if (t >= 1.1) Cleanup();
        }

        private void Unpause()
        {
            if (!pausedByUs) return;
            pausedByUs = false;
            Time.timeScale = timeScaleBefore > 0f ? timeScaleBefore : 1f;   // never carry a stopped clock on
        }

        /// <summary>
        /// Stops game time while the camera flies (the planets stay where they are at the click,
        /// which is the moment the new scene starts from) WITHOUT KSP's pause: that fires
        /// onGamePause, which stops the music (stock MusicLogic, soundtrack mods). Time.timeScale = 0
        /// freezes physics, orbits and the universal time just the same. Coming from the pause
        /// menu (Space Center button there), the game is unpaused first so the music resumes.
        /// </summary>
        private void FreezeTime()
        {
            try { if (FlightDriver.Pause) FlightDriver.SetPause(false, false); } catch { }
            InputLockManager.RemoveControlLock("gamePause");
            timeScaleBefore = Time.timeScale > 0f ? Time.timeScale : 1f;
            Time.timeScale = 0f;
            pausedByUs = true;
            HideHud();   // SetPause fires onShowUI
        }

        /// <summary>The whole HUD off while the bars are up: the event (mods' windows) and the
        /// UI canvases directly (KSP's loading mask shows them directly, bypassing the event's flag).</summary>
        private void HideHud()
        {
            try
            {
                GameEvents.onHideUI.Fire();
                if (UIMasterController.Instance != null) UIMasterController.Instance.HideUI();
            }
            catch (Exception e) { Log.Warn("hide HUD: " + e.Message); }
            uiHidden = true;
            canvasScanFrame = 0;
        }

        private readonly System.Collections.Generic.List<Canvas> hiddenCanvases = new System.Collections.Generic.List<Canvas>();
        private int canvasScanFrame;

        /// <summary>
        /// Screen-space canvases outside the game's HUD (mods' windows and toolbars, the game's own
        /// dialogs) follow neither HideUI nor, always, the onHideUI event, and a new scene brings
        /// new ones: while a transition holds the HUD they are switched off as they turn up, and
        /// switched on again when it ends. World-space canvases belong to the scene and stay.
        /// </summary>
        private void HideCanvases()
        {
            if (!uiHidden || phase == Phase.Idle || Time.frameCount < canvasScanFrame) return;
            canvasScanFrame = Time.frameCount + 5;
            try
            {
                foreach (Canvas c in UnityEngine.Object.FindObjectsOfType<Canvas>())
                {
                    if (c == null || !c.enabled || !c.isRootCanvas || c.renderMode == RenderMode.WorldSpace) continue;
                    if (c.transform.root.name.StartsWith("Seamless", StringComparison.Ordinal)) continue;
                    c.enabled = false;
                    hiddenCanvases.Add(c);
                }
            }
            catch (Exception e) { Log.Warn("hiding canvases: " + e.Message); }
        }

        private void RestoreCanvases()
        {
            foreach (Canvas c in hiddenCanvases)
            {
                try { if (c != null) c.enabled = true; } catch { }
            }
            hiddenCanvases.Clear();
        }

        // the craft whose recovery was just asked for (KSP saves and loads the Space Center next)
        private Vessel recovering;
        private int recoveringFrame = -100;
        private void OnRecoveryRequested(Vessel v) { recovering = v; recoveringFrame = Time.frameCount; }
        // "Revert to VAB / SPH" was just asked for (KSP saves the pre-launch state and loads the editor next)
        private int revertFrame = -100;
        private void OnRevertToPrelaunch(FlightState fs) { revertFrame = Time.frameCount; }
        private int revertLaunchFrame = -100;
        private void OnRevertToLaunch(FlightState fs) { revertLaunchFrame = Time.frameCount; }

        private void OnLauncherReady()
        {
            if (phase != Phase.Idle && uiHidden) rehideUi = true;
        }

        /// <summary>Re-hide the canvases every frame while the card covers the scene: the game's
        /// loading mask re-shows them (ShowUI at the end of its show duration), bypassing the event.</summary>
        private void KeepHudOff()
        {
            try
            {
                // only when something showed it again (HideUI logs a line every time it runs)
                UIMasterController ui = UIMasterController.Instance;
                if (ui != null && ((ui.uiCamera != null && ui.uiCamera.enabled) || (ui.mainCanvas != null && ui.mainCanvas.enabled)
                                   || (ui.appCanvas != null && ui.appCanvas.enabled)))
                    ui.HideUI();
            }
            catch { }
            if (rehideUi)
            {
                // a frame after the toolbar came up, when mods that show their windows on it
                // (Kerbalism) have done so
                rehideUi = false;
                try { GameEvents.onHideUI.Fire(); } catch (Exception e) { Log.Warn("hide HUDs: " + e.Message); }
            }
            uiHidden = true;
        }

        private void Fail()
        {
            Unpause();
            Phase was = phase;
            try { if (phase == Phase.Arrive && rig != null) rig.HandBack(); } catch { }
            try { if (phase == Phase.ArriveKsc) ReleaseKsc(); } catch { }
            try { if (drv != null && (was == Phase.Depart || was == Phase.Capture)) drv.Leave(); } catch { }
            try { if (reenableOnFail != null) reenableOnFail.enabled = true; } catch { }
            reenableOnFail = null;
            Cleanup();
            if (!loadIssued && (was == Phase.Depart || was == Phase.Capture || was == Phase.PendingLoad))
            {
                loadIssued = true;
                bypass = true;
                HighLogic.LoadScene(targetScene);
            }
        }

        private void Cleanup()
        {
            if (measuring)
            {
                measuring = false;
                Milestone(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "transition done ({0} frames over 0.1 s, longest {1:F1} s)", stallFrames, maxStall));
                if (!MaskHidden()) stockEndPending = true;
                else Log.Info("KSP's own loading screen had already ended");
            }
            phase = Phase.Idle;
            doorLook = false;
            if (doorCamDrivers != null)
            {
                if (HighLogic.LoadedScene == GameScenes.EDITOR)
                    foreach (Behaviour b in doorCamDrivers) if (b != null) b.enabled = true;
                doorCamDrivers = null;
            }
            KscTerrainOn();
            try { if (overlay != null) overlay.Destroy(); } catch { }
            overlay = null;
            RestoreOrbits();   // back to normal once the reveal is over
            InputLockManager.RemoveControlLock(LockId);
            Unpause();
            RestoreCanvases();
            if (uiHidden)
            {
                try
                {
                    GameEvents.onShowUI.Fire();
                    if (UIMasterController.Instance != null) UIMasterController.Instance.ShowUI();
                }
                catch { }
            }
            uiHidden = false;
            sceneHudHidden = false;
            rig = null;
            kscRig = null;
            drv = null;
            departAnchor = null;
            departAlive = null;
            travelCenter = null;
            noRise = false;
            riseRequired = false;
            staticDepart = false;
            pullBack = false;
            inSceneSwitch = false;
            recovering = null;
            if (preloadRanges != null && inSceneTarget != null)
                try { inSceneTarget.vesselRanges = preloadRanges; } catch { }   // loaded ahead, never switched to
            preloadRanges = null;
            preloadTried = false;
            inSceneTarget = null;
            directFlight = directArrive = false;
            scaledFixOn = false;
            scaledFixBody = null;
            scaledFixApartRun = 0;
            departVessel = null;
            arriveVessel = null;
            switchVessel = null;
            departTarget = estPose = null;
        }

        /// <summary>Keeps every loaded vessel on rails while the camera is far away: KSP switches
        /// the terrain (and its colliders) off when the camera is high above it.</summary>
        private static void HoldVessels()
        {
            try
            {
                var loaded = FlightGlobals.VesselsLoaded;
                for (int i = 0; i < loaded.Count; i++)
                    if (loaded[i] != null && !loaded[i].packed) loaded[i].GoOnRails();
                OrbitPhysicsManager.HoldVesselUnpack(10);
            }
            catch { }
        }
    }
}
