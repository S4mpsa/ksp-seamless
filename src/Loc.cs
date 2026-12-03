using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using KSP.Localization;

namespace Seamless
{
    /// <summary>
    /// The text on the cards, translatable through KSP's localizer. Each line has a key
    /// (#LOC_Seamless_&lt;id&gt;) in GameData/Seamless/Localization/&lt;language&gt;.cfg; the English
    /// table below is the source of en-us.cfg (tools/gen_loc.py writes it) and the fallback when
    /// a key is missing, so a missing or partial translation shows English, never a raw key.
    /// Templates use KSP's grammar: &lt;&lt;1&gt;&gt; for a value, &lt;&lt;2[zero/one/more]&gt;&gt; for a
    /// plural form chosen by a plain number (English: "moons/moon/moons"; other languages list
    /// their own forms). Separators between facts ("   ·   ") and line breaks stay in code: the
    /// grammar engine collapses runs of spaces around values.
    /// Terms KSP itself translates (facility names, game modes) use the game's own keys.
    /// </summary>
    internal static class Loc
    {
        internal const string Prefix = "#LOC_Seamless_";

        internal static readonly Dictionary<string, string> En = new Dictionary<string, string>
        {
            // craft and save names when they have none
            { "NewVessel", "New vessel" },
            { "Vessel", "Vessel" },
            { "LaunchPad", "Launch Pad" },

            // a craft's situation (the body's name)
            { "LandedAt", "Landed at <<1>>" },
            { "SplashedAt", "Splashed down at <<1>>" },
            { "ReadyAt", "Ready to launch at <<1>>" },
            { "FlyingOver", "Flying over <<1>>" },
            { "SubOrbitalAt", "Sub-orbital at <<1>>" },
            { "OrbitingBody", "Orbiting <<1>>" },
            { "EscapingBody", "Escaping <<1>>" },
            { "DockedAt", "Docked at <<1>>" },

            // what is happening (a craft's name)
            { "RevertingToLaunch", "Reverting to launch" },
            { "Reverting", "Reverting <<1>>" },
            { "Recovering", "Recovering <<1>>" },
            { "LeavingSave", "Leaving <<1>>" },
            { "Quickload", "Quickload" },
            { "LoadingTheSave", "Loading the save" },
            { "LoadingFile", "Loading <<1>>" },

            // a craft's card
            { "Ap", "Ap <<1>>" },
            { "Pe", "Pe <<1>>" },
            { "KerbalsAboard", "<<1>> <<2[Kerbals/Kerbal/Kerbals]>> aboard" },
            { "MissionDays", "<<1>> <<2[days/day/days]>> into the mission" },
            { "MissionHours", "<<1>> <<2[hours/hour/hours]>> into the mission" },
            { "MissionMinutes", "<<1>> <<2[minutes/minute/minutes]>> into the mission" },
            { "TimeTo", "<<1>> to <<2>>" },
            { "NextManeuver", "the next maneuver" },
            { "BodyArrival", "<<1>> arrival" },
            { "LeavingBody", "leaving <<1>>" },
            { "AnAlarm", "an alarm" },
            { "NamedAlarm", "the \"<<1>>\" alarm" },

            // lengths of time (the number twice: as shown, and plain for the plural)
            { "Days", "<<1>> <<2[days/day/days]>>" },
            { "Hours", "<<1>> <<2[hours/hour/hours]>>" },
            { "Minutes", "<<1>> <<2[minutes/minute/minutes]>>" },
            { "Seconds", "<<1>> <<2[seconds/second/seconds]>>" },

            // distances
            { "Km", "<<1>> km" },
            { "Gm", "<<1>> Gm" },

            // orbits (the body's name is the title above)
            { "Orbit", "Orbit" },
            { "SynchronousOrbit", "Synchronous Orbit" },
            { "LowOrbit", "Low Orbit" },
            { "HighOrbit", "High Orbit" },
            { "EllipticalOrbit", "Elliptical Orbit" },

            // a planet's card
            { "Radius", "Radius <<1>>" },
            { "Gravity", "Gravity <<1>> g" },
            { "Atmosphere", "Atmosphere <<1>> atm, <<2>> high" },
            { "AtmosphereOxygen", "Atmosphere <<1>> atm, <<2>> high, oxygen" },
            { "NoAtmosphere", "No atmosphere" },
            { "TidallyLocked", "Tidally locked" },
            { "DayLength", "Day <<1>>" },
            { "Planets", "<<1>> <<2[planets/planet/planets]>>" },
            { "Moons", "<<1>> <<2[moons/moon/moons]>>" },

            // a save's card
            { "Funds", "<<1>> funds" },
            { "Science", "<<1>> science" },
            { "Reputation", "<<1>> reputation" },
            { "FlightsInProgress", "<<1>> <<2[flights/flight/flights]>> in progress" },
        };

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>The line <paramref name="id"/> in the player's language, its values filled in.</summary>
        public static string T(string id, params object[] args)
        {
            En.TryGetValue(id, out string english);
            if (english == null) english = id;
            string[] a = new string[args != null ? args.Length : 0];
            for (int i = 0; i < a.Length; i++) a[i] = args[i] != null ? Convert.ToString(args[i], Inv) : "";
            try
            {
                if (Localizer.Instance != null)
                {
                    string key = Prefix + id;
                    bool has = Localizer.TryGetStringByTag(key, out string _);
                    if (a.Length == 0) return has ? Localizer.Format(key) : english;
                    // The grammar engine collapses runs of spaces inside a value ("x  y" -> "x y"),
                    // drops what follows a '^' (its gender marks) and reads a value starting with '#'
                    // as a key: names (craft, save, alarm) and text already built go in as
                    // private-use placeholders and are put back afterwards. Plain numbers stay, the
                    // plural forms are chosen by them.
                    string[] p = new string[a.Length];
                    for (int i = 0; i < a.Length; i++) p[i] = IsPlainNumber(a[i]) ? a[i] : Token(i);
                    string s = Localizer.Format(has ? key : english, p);
                    if (!string.IsNullOrEmpty(s))
                    {
                        for (int i = 0; i < a.Length; i++)
                            if (!ReferenceEquals(p[i], a[i])) s = s.Replace(Token(i), a[i]);
                        return s;
                    }
                }
            }
            catch { }
            return Simple(english, a);
        }

        /// <summary>A term the game translates itself (its own key), or the English given.</summary>
        public static string Stock(string tag, string english)
        {
            try
            {
                if (Localizer.Instance != null && Localizer.TryGetStringByTag(tag, out string _))
                {
                    string s = Localizer.Format(tag);
                    if (!string.IsNullOrEmpty(s) && !s.StartsWith("#", StringComparison.Ordinal)) return s;
                }
            }
            catch { }
            return english;
        }

        /// <summary>"3 moons": a count shown with thousands separators, its plural from the plain number.</summary>
        public static string Count(string id, double n, string format = "N0")
        {
            return T(id, n.ToString(format, Inv), PluralNumber(n));
        }

        /// <summary>The number the grammar engine picks a plural form by: no thousands separators
        /// ("1,234" reads as 1).</summary>
        public static string PluralNumber(double n)
        {
            return n == Math.Floor(n) ? ((long)n).ToString(Inv) : n.ToString("0.###", Inv);
        }

        private static string Token(int i)
        {
            return ((char)0xE000).ToString() + i.ToString(Inv) + ((char)0xE001).ToString();
        }

        private static bool IsPlainNumber(string v)
        {
            if (string.IsNullOrEmpty(v)) return false;
            for (int i = 0; i < v.Length; i++)
            {
                char c = v[i];
                if (!(c >= '0' && c <= '9') && c != '.' && !(c == '-' && i == 0)) return false;
            }
            return true;
        }

        private static readonly Regex Value =new Regex(@"<<(\d+)(?:\[([^\]]*)\])?>>");

        /// <summary>English rendering without the game's localizer (its values as given, plural
        /// forms zero/one/more).</summary>
        internal static string Simple(string template, string[] a)
        {
            return Value.Replace(template, m =>
            {
                int i = int.Parse(m.Groups[1].Value, Inv) - 1;
                string v = i >= 0 && i < a.Length ? a[i] : "";
                if (!m.Groups[2].Success) return v;
                string[] forms = m.Groups[2].Value.Split(new[] { '/' });
                double.TryParse(v, NumberStyles.Float, Inv, out double n);
                int pick = n == 0 ? 0 : n == 1 ? 1 : 2;
                return forms[Math.Min(pick, forms.Length - 1)];
            });
        }
    }
}
