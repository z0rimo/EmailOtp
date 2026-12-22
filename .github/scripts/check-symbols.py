"""Checks that nuget.org's symbol server has the PDB of every assembly in the given packages.

usage: check-symbols.py [--attempts N] [--delay SECONDS] <nupkg>...

The symbol server needs a few minutes after a push, and a CDN in front of it can keep answering 404 for a
while after the first miss. Each retry therefore adds a query string that the server ignores but the cache
does not. Exits 1 if a PDB is still missing after the last attempt.
"""
import argparse, struct, sys, time, urllib.error, urllib.request, zipfile

parser = argparse.ArgumentParser()
parser.add_argument("--attempts", type=int, default=1)
parser.add_argument("--delay", type=int, default=60)
parser.add_argument("packages", nargs="+")
args = parser.parse_args()


def pdbs(package):
    """(entry, pdb file name, symbol key, checksum header) for each assembly with a portable PDB reference."""
    with zipfile.ZipFile(package) as z:
        for entry in z.namelist():
            if not entry.endswith(".dll"):
                continue
            data = z.read(entry)
            rsds = data.find(b"RSDS")
            if rsds < 0:
                yield entry, None, None, None
                continue
            guid = data[rsds + 4:rsds + 20]
            a, b, c = struct.unpack("<IHH", guid[:8])
            key = "%08x%04x%04x%s" % (a, b, c, guid[8:].hex()) + "ffffffff"
            sha = data.find(b"SHA256\0")
            checksum = "SHA256:" + data[sha + 7:sha + 39].hex() if sha >= 0 else None
            yield entry, entry.rsplit("/", 1)[-1][:-4] + ".pdb", key, checksum


def found(pdb, key, checksum, attempt):
    url = f"https://symbols.nuget.org/download/symbols/{pdb}/{key}/{pdb}"
    if attempt > 1:
        url += f"?attempt={attempt}-{int(time.time())}"
    request = urllib.request.Request(url, headers={"SymbolChecksum": checksum} if checksum else {})
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.read(4) == b"BSJB", "ok"
    except urllib.error.HTTPError as e:
        return False, str(e.code)
    except (urllib.error.URLError, TimeoutError) as e:
        return False, type(e).__name__


entries = [(p.rsplit("/", 1)[-1], *item) for p in args.packages for item in pdbs(p)]
# An assembly without a PDB reference cannot get one later: report it once and keep it as a failure.
permanent = [(package, entry) for package, entry, pdb, _, _ in entries if pdb is None]
for package, entry in permanent:
    print(f"MISSING {package} {entry}: no PDB reference in the assembly")
pending = [e for e in entries if e[2] is not None]
for attempt in range(1, args.attempts + 1):
    still = []
    for package, entry, pdb, key, checksum in pending:
        ok, why = found(pdb, key, checksum, attempt)
        print(f"{'ok     ' if ok else 'MISSING'} {package} {entry} (attempt {attempt}: {why})")
        if not ok:
            still.append((package, entry, pdb, key, checksum))
    pending = still
    if not pending or attempt == args.attempts:
        break
    time.sleep(args.delay)
sys.exit(1 if permanent or pending else 0)
