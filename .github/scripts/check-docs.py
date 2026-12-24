"""Fails a CI step if the Markdown files show a wrong install command or a broken link.

usage: check-docs.py [repo-root]

Install commands: every `dotnet add package`, `dotnet package add`, `Install-Package`, `#:package`,
`<PackageReference>`, `<PackageVersion>` and NuGet package link that names an EmailOtp package must use one of the
package IDs built from src/ (for example `Zolab.EmailOtp`), and a version it pins must not be newer than the version
in Directory.Build.props. A floating version or a range is held to its lowest version. The version the samples use is held to
the same limit. Other packages, such as EF Core providers, are not checked.

Links: a relative link must point to a file or folder in the repository, and an anchor (`#...`) must match a
heading or an `id`/`name` in the target file. Links to this repository's main branch on GitHub are checked the same
way. Other web links are not fetched. Links in code blocks and inline code are skipped; install commands are
checked there too.

This reads Markdown line by line and covers the forms the documents here use (ATX and setext headings, fenced and
indented code, blockquotes, inline and reference links). It is not a full CommonMark parser.
"""
import html, pathlib, re, sys, unicodedata, urllib.parse
import xml.etree.ElementTree as ET

root = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else ".").resolve()
problems = []


def version_tuple(text):
    """NuGet version as (major, minor, patch, revision). A pre-release label and build metadata are ignored."""
    match = re.fullmatch(r"(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?", text)
    return tuple(int(part or 0) for part in match.groups()) if match else None


def property_value(path, name):
    element = ET.parse(path).getroot().find(f"PropertyGroup/{name}")
    return element.text.strip() if element is not None and element.text else None


repo_version = property_value(root / "Directory.Build.props", "Version")
if version_tuple(repo_version or "") is None:
    sys.exit(f"Directory.Build.props: no usable <Version> ({repo_version!r})")
package_ids = sorted(property_value(p, "PackageId") for p in root.glob("src/*/*.csproj")
                     if property_value(p, "PackageId"))
if not package_ids:
    sys.exit("src/: no project sets <PackageId>")
print(f"repository version {repo_version}; packages {', '.join(package_ids)}")


def check_version(where, package, version):
    if not version or "$(" in version:
        return
    parsed = version_tuple(version)
    if parsed is None:
        # A floating version (0.2.*) or a range ([0.2.0,0.3.0)) is held to its lowest version, with * read as 0.
        lowest = re.match(r"^[\[(]?\s*(\d+(?:\.(?:\d+|\*)){0,3})", version) if re.fullmatch(r"[\d.*\[\](), -]+", version) else None
        if not lowest:
            if not re.fullmatch(r"[\[(]\s*,.*", version):
                problems.append(f"{where}: {package} has a version that cannot be read: {version}")
            return
        numbers = [int(n) if n != "*" else 0 for n in lowest.group(1).split(".")]
        parsed = tuple((numbers + [0, 0, 0, 0])[:4])
    if parsed > version_tuple(repo_version):
        problems.append(f"{where}: {package} {version} is newer than the repository version {repo_version}")


def check_package(where, package, version=None):
    if "emailotp" not in package.lower():
        return
    if package not in package_ids:
        problems.append(f"{where}: unknown package ID {package} (expected one of {', '.join(package_ids)})")
        return
    check_version(where, package, version)


samples_props = root / "samples" / "Directory.Build.props"
if samples_props.exists():
    check_version("samples/Directory.Build.props", "EmailOtpVersion",
                  property_value(samples_props, "EmailOtpVersion"))

QUOTE = re.compile(r"^(?: {0,3}>[ ]?)+")
LIST_ITEM = re.compile(r"^ {0,3}(?:[-*+]|\d+[.)])\s")
INDENTED = re.compile(r"^(?: {4}|\t)")
# An element whose start tag is not finished yet, or that is open and not yet closed (its version may be a child).
UNCLOSED_REFERENCE = re.compile(
    r"<Package(?:Reference|Version)(?:$|\s[^>]*$|\s[^>]*(?<!/)>(?:(?!</Package(?:Reference|Version)>).)*$)")
# A shell line that continues on the next one (bash \, PowerShell `, cmd ^).
CONTINUED = re.compile(r"\s[\\`^]\s*$")
CHILD_VERSION = re.compile(r"<Version>\s*([^<\s]+)\s*</Version>")
FENCE = re.compile(r"^ {0,3}(`{3,}|~{3,})")
LIST_FENCE = re.compile(r"^\s*(`{3,}|~{3,})")  # a fence inside a list item is indented with the item
INLINE_CODE = re.compile(r"(`+)(?:(?!\1).)+?\1")
INSTALL = [
    # The options of a command end where the shell starts another one (&&, ||, ;, |).
    re.compile(r"dotnet\s+add\s+(?:\S+\s+)?package\s+(?P<id>[\w.-]+)(?P<rest>[^&;|]*)"),
    re.compile(r"dotnet\s+package\s+add\s+(?P<id>[\w.-]+)(?:@(?P<version>[^\s&;|`]+))?(?P<rest>[^&;|]*)"),
    re.compile(r"#:package\s+(?P<id>[\w.-]+)(?:@(?P<version>[^\s`]+))?"),
    re.compile(r"Install-Package\s+(?P<id>[\w.-]+)(?P<rest>[^&;|]*)"),
    # Attributes may come in any order; the ID is read from Include (or Update) below.
    re.compile(r"<Package(?:Reference|Version)\b(?P<attributes>[^>]*?)(?:/>|>(?P<body>.*?)</Package(?:Reference|Version)>|>|$)"),
    re.compile(r"nuget\.org/packages/(?P<id>[\w.-]+?)(?:/(?P<version>\d[\w.-]*?))?/?(?=[\s)\]\"'>#?]|$)"),
]
VERSION_OPTION = re.compile(r"(?:--version|-v|-Version|-RequiredVersion)(?:\s+|=)[\"']?([^\s\"'`]+)")
ATTRIBUTE = re.compile(r"\b(Include|Update|Version)\s*=\s*(?:\"([^\"]*)\"|'([^']*)')")
LINK_START = re.compile(r"\]\(\s*")
REFERENCE = re.compile(r"^ {0,3}\[(?!\^)[^\]]+\]:\s*(?:<([^>]*)>|(\S+))")
HTML_LINK = re.compile(r"<(?:a|img)\s[^>]*?(?:href|src)=\"([^\"]+)\"", re.I)
HTML_ID = re.compile(r"<[a-z]+\s[^>]*?(?:id|name)=\"([^\"]+)\"", re.I)
HEADING = re.compile(r"^ {0,3}#{1,6}\s+(.*?)\s*#*\s*$")
SETEXT_UNDERLINE = re.compile(r"^ {0,3}(=+|-+)\s*$")
NOT_PARAGRAPH = re.compile(r"^\s*$|^ {0,3}(?:#|>|[-*+]\s|\d+[.)]\s|\||<)")
OWN_REPO = re.compile(r"https://github\.com/z0rimo/EmailOtp/(?:blob|tree)/main/([^?#]*)(#.*)?$")


def inline_link_targets(line):
    """Destinations of inline links and images, `[text](destination "title")`. A destination may be written in
    angle brackets, or bare with balanced parentheses, as CommonMark allows."""
    targets = []
    line = line.replace("\\\\", "\0\0").replace("\\[", "\0\0").replace("\\]", "\0\0")  # escaped text, same length
    for start in LINK_START.finditer(line):
        if "[" not in line[:start.start()]:
            continue
        i = start.end()
        if line.startswith("<", i):
            end = line.find(">", i)
            if end > i:
                targets.append(line[i + 1:end])
            continue
        depth, j = 0, i
        while j < len(line) and not line[j].isspace():
            if line[j] == "\\":
                j += 2
                continue
            if line[j] == "(":
                depth += 1
            elif line[j] == ")":
                if depth == 0:
                    break
                depth -= 1
            j += 1
        if j > i:
            targets.append(re.sub(r"\\([!-/:-@\[-`{-~])", r"\1", line[i:j]))
    return targets


def mask_inline_code(line):
    return INLINE_CODE.sub(lambda match: " " * len(match.group()), line)


def strip_emphasis(text):
    for _ in range(3):
        text = re.sub(r"(\*\*|__)(?=\S)(.+?)(?<=\S)\1", r"\2", text)
        text = re.sub(r"(?<![\w*])([*_])(?=\S)(.+?)(?<=\S)\1(?![\w*])", r"\2", text)
    return text


def slug(heading):
    """The anchor GitHub gives a heading: its text without markup, lower case, punctuation removed except - and _,
    spaces turned into hyphens. Underscores inside code spans are kept."""
    parts = re.split(r"(`+[^`]*`+)", heading)
    text = "".join(part.strip("`") if part.startswith("`") else strip_emphasis(part) for part in parts)
    text = html.unescape(re.sub(r"<[^>]+>", "", text))
    text = re.sub(r"!?\[([^\]]*)\]\([^)]*\)", r"\1", text).lower()
    text = "".join(c for c in text if c in " -_" or unicodedata.category(c)[0] in "LNM")
    return text.replace(" ", "-")


def markdown_lines(path):
    """Yields (line number, line without blockquote markers, the same without inline code, inside a code block).
    Fenced blocks (also inside blockquotes) and indented code blocks count as code. An indented line inside a list
    counts as list content, not code. HTML comments, also over several lines, are removed."""
    fence, fence_in_list, previous_blank, indented, in_list, in_comment, comment_line = None, False, True, False, False, False, 0
    for number, raw in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        line = QUOTE.sub("", raw)
        if fence:
            match = (LIST_FENCE if fence_in_list else FENCE).match(line)
            # A closing fence has nothing after it; ```text inside a ```markdown block is content.
            if (match and match.group(1)[0] == fence[0] and len(match.group(1)) >= len(fence)
                    and not line[match.end():].strip()):
                fence = None
            yield number, line, line, True
            continue
        if in_comment:
            # Inside a comment, backticks are text, so the closer is looked for in the line as written.
            end = line.find("-->")
            if end < 0:
                continue
            line, in_comment, indented = line[end + 3:], False, False
        elif line.strip() and INDENTED.match(line) and not in_list and (previous_blank or indented):
            indented, previous_blank = True, False
            yield number, line, line, True
            continue
        # An opener inside inline code is text, so openers are looked for with code spans blanked out.
        masked = mask_inline_code(line)
        while (start := masked.find("<!--")) >= 0:
            end = line.find("-->", start + 4)
            if end < 0:
                line, in_comment, comment_line = line[:start], True, number
                break
            line, masked = line[:start] + line[end + 3:], masked[:start] + masked[end + 3:]
        match = (LIST_FENCE if in_list else FENCE).match(line)
        if match:
            fence, fence_in_list, previous_blank, indented = match.group(1), in_list, False, False
            continue
        if not line.strip():
            previous_blank = True
            yield number, line, line, indented
            continue
        if LIST_ITEM.match(line):
            in_list = True
        elif not line.startswith((" ", "\t")):
            in_list = False
        indented, previous_blank = False, False
        yield number, line, INLINE_CODE.sub("", line), False
    if in_comment:
        problems.append(f"{path.relative_to(root)}:{comment_line}: HTML comment is never closed")


anchor_cache = {}


def anchors(path):
    if path not in anchor_cache:
        found, counts, previous = set(), {}, None
        for _, line, _, in_code in markdown_lines(path):
            if in_code:
                previous = None
                continue
            found.update(HTML_ID.findall(line))
            heading = HEADING.match(line)
            text = heading.group(1) if heading else None
            if text is None and previous is not None and SETEXT_UNDERLINE.match(line):
                text = previous.strip()
            previous = None if heading or NOT_PARAGRAPH.match(line) or SETEXT_UNDERLINE.match(line) else line
            if text is not None:
                base = slug(text)
                count = counts.get(base, 0)
                counts[base] = count + 1
                found.add(base if count == 0 else f"{base}-{count}")
        anchor_cache[path] = found
    return anchor_cache[path]


def check_link(where, source, target):
    own = OWN_REPO.match(target)
    if own:
        target_path, fragment = root / own.group(1), (own.group(2) or "")[1:]
    elif re.match(r"^[a-z][a-z0-9+.-]*:", target, re.I) or target.startswith("//"):
        return
    else:
        path_part, _, fragment = target.partition("#")
        path_part = path_part.split("?")[0]
        target_path = source if not path_part else (
            root / path_part.lstrip("/") if path_part.startswith("/") else source.parent / path_part)
    target_path = pathlib.Path(html.unescape(urllib.parse.unquote(str(target_path)))).resolve()
    fragment = html.unescape(urllib.parse.unquote(fragment))
    if not target_path.is_relative_to(root):
        problems.append(f"{where}: link leaves the repository: {target}")
        return
    if not target_path.exists():
        problems.append(f"{where}: link target does not exist: {target}")
        return
    if fragment and target_path.suffix.lower() == ".md":
        if fragment.lower() not in {a.lower() for a in anchors(target_path)}:
            problems.append(f"{where}: anchor #{fragment} is not in {target_path.relative_to(root)}")


files = sorted(p for p in root.rglob("*.md")
               if not any(part.startswith(".") and part != ".github" or part in ("bin", "obj", "node_modules")
                          for part in p.relative_to(root).parts))
links = installs = 0
for path in files:
    relative = path.relative_to(root)
    carry, carry_start = "", 0
    for number, raw, line, in_code in markdown_lines(path):
        where = f"{relative}:{number}"
        # An XML element can span several lines; read it whole before looking for its version.
        text = f"{carry} {raw.strip()}" if carry else raw
        if not carry:
            carry_start = number
        if in_code and CONTINUED.search(text):
            carry = CONTINUED.sub("", text)
        else:
            carry = text if UNCLOSED_REFERENCE.search(text) else ""
        if carry and number - carry_start >= 20:
            # An element left open must not hide the install commands after it.
            problems.append(f"{relative}:{carry_start}: package reference element is not closed within 20 lines")
            carry, text = "", raw
        for pattern in [] if carry else INSTALL:
            for match in pattern.finditer(text):
                installs += 1
                groups = match.groupdict()
                if groups.get("attributes") is not None:
                    values = {name: a or b for name, a, b in ATTRIBUTE.findall(groups["attributes"])}
                    child = CHILD_VERSION.search(groups.get("body") or "")
                    package = values.get("Include") or values.get("Update") or ""
                    version = values.get("Version") or (child and child.group(1))
                else:
                    package, version = groups["id"], groups.get("version")
                    if version is None and groups.get("rest") is not None:
                        option = VERSION_OPTION.search(groups["rest"])
                        version = option and option.group(1)
                check_package(where, package, version)
        if in_code:
            continue
        for target in inline_link_targets(line) + [a or b for a, b in REFERENCE.findall(line)] + HTML_LINK.findall(line):
            links += 1
            check_link(where, path, target)

    if carry:
        problems.append(f"{relative}:{carry_start}: package reference element is not closed")
print(f"checked {len(files)} Markdown files: {installs} package references, {links} links")
for problem in problems:
    print(f"::error::{problem}")
sys.exit(1 if problems else 0)
