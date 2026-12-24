"""Prints a short Markdown record of a compatibility job: the packages restored and the test counts.

usage: summarize-run.py <results-dir> <project.assets.json>...

Only reports; check-tests.py decides whether the job passes.
"""
import json, pathlib, sys, xml.etree.ElementTree as ET

PREFIXES = ("Microsoft.EntityFrameworkCore/", "Microsoft.EntityFrameworkCore.Relational/",
            "Microsoft.EntityFrameworkCore.SqlServer/", "Microsoft.EntityFrameworkCore.Sqlite/",
            "Microsoft.Extensions.DependencyInjection/", "Npgsql.EntityFrameworkCore.PostgreSQL/",
            "System.Security.Cryptography.Pkcs/", "Zolab.EmailOtp")
results, assets = pathlib.Path(sys.argv[1]), sys.argv[2:]
for path in assets:
    file = pathlib.Path(path)
    if file.is_file():
        print(f"Restored ({file.parent.parent.name}):")
        for name in sorted(json.loads(file.read_text())["libraries"]):
            if name.startswith(PREFIXES):
                print(f"- {name}")
ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
print("Test runs:")
files = sorted(results.rglob("*.trx")) if results.is_dir() else []
for trx in files:
    counters = ET.parse(trx).getroot().find("t:ResultSummary/t:Counters", ns)
    if counters is None:
        print(f"- {trx.name}: no result summary")
    else:
        print(f"- {trx.name}: total {counters.get('total')}, executed {counters.get('executed')}, "
              f"passed {counters.get('passed')}, failed {counters.get('failed')}, skipped {counters.get('notExecuted')}")
if not files:
    print("- none")
