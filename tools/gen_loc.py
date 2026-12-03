"""Write GameData/Seamless/Localization/en-us.cfg from the English table in src/Loc.cs.

The table is the one source of the English text: Loc.T falls back to it when a key is missing,
and this file is what KSP's localizer reads (and what translators copy):

    python -I tools/gen_loc.py            write en-us.cfg
    python -I tools/gen_loc.py --check    exit 1 if en-us.cfg is out of date
"""
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "src" / "Loc.cs"
OUT = ROOT / "GameData" / "Seamless" / "Localization" / "en-us.cfg"

ENTRY = re.compile(r'\{\s*"(\w+)",\s*"((?:[^"\\]|\\.)*)"\s*\}')
COMMENT = re.compile(r'^\s*//\s?(.*)$')


def unescape(s):
    return s.replace('\\"', '"').replace('\\\\', '\\')


def build():
    text = SRC.read_text(encoding="utf-8")
    start = text.index("En = new Dictionary<string, string>")
    end = text.index("};", start)
    body = text[start:end].splitlines()
    out = [
        "// Seamless - the text on its cards (KSP's localizer).",
        "// Generated from src/Loc.cs by tools/gen_loc.py: edit the table there, not this file.",
        "// To translate: copy this file as <language>.cfg (e.g. de-de.cfg, ru.cfg, zh-cn.cfg), rename",
        "// the en-us node below to the same code and translate the text after each '='. Keep the",
        "// <<1>> values; a plural form is <<2[zero/one/more]>> (list your language's forms). A key",
        "// left out shows in English.",
        "Localization",
        "{",
        "\ten-us",
        "\t{",
    ]
    n = 0
    for line in body:
        m = ENTRY.search(line)
        if m:
            key, value = m.group(1), unescape(m.group(2))
            if "\n" in value or "//" in value:
                sys.exit("unsupported text for %s: %r" % (key, value))
            out.append("\t\t#LOC_Seamless_%s = %s" % (key, value))
            n += 1
            continue
        c = COMMENT.match(line)
        if c and c.group(1):
            out.append("\t\t// " + c.group(1))
    out += ["\t}", "}", ""]
    return "\r\n".join(out), n


def main():
    content, n = build()
    if "--check" in sys.argv:
        current = OUT.read_text(encoding="utf-8") if OUT.exists() else ""
        if current.replace("\r\n", "\n") != content.replace("\r\n", "\n"):
            print("en-us.cfg is out of date: run python -I tools/gen_loc.py")
            sys.exit(1)
        print("en-us.cfg up to date (%d lines of text)" % n)
        return
    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_bytes(content.encode("utf-8"))
    print("wrote %s (%d lines of text)" % (OUT, n))


if __name__ == "__main__":
    main()
