"""Fails a CI step if a test run skipped tests or did not run.

usage: check-tests.py <results-dir> <expected-runs>

Reads the TRX files that `dotnet test --logger trx` wrote, one per test project and target framework. A run counts
only if it executed at least one test. The step fails if a test was skipped (TRX counts it as not executed), if
fewer runs than expected are found, or if a run executed nothing. Tests that a job does not run at all, such as the
SQL Server tests on Windows, are left out by the job's filter, not skipped.
"""
import pathlib, sys, xml.etree.ElementTree as ET

folder, expected = pathlib.Path(sys.argv[1]), int(sys.argv[2])
ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
problems, runs = [], 0
files = sorted(folder.rglob("*.trx"))
for trx in files:
    root = ET.parse(trx).getroot()
    counters = root.find("t:ResultSummary/t:Counters", ns)
    if counters is None:
        problems.append(f"{trx.name}: no result summary")
        continue
    executed = int(counters.get("executed", "0"))
    skipped = int(counters.get("notExecuted", "0"))
    skipped_tests = [r.get("testName") for r in root.iterfind("t:Results/t:UnitTestResult", ns)
                     if r.get("outcome") == "NotExecuted"]
    print(f"{trx.name}: executed {executed}, skipped {skipped}")
    if executed > 0:
        runs += 1
    else:
        problems.append(f"{trx.name}: no test was executed")
    if skipped:
        problems.append(f"{trx.name}: {skipped} skipped: " + ", ".join(skipped_tests[:10]))
if runs < expected:
    problems.append(f"expected {expected} test runs with results, found {runs} ({len(files)} TRX files)")
for problem in problems:
    print(f"::error title=Test results::{problem}")
sys.exit(1 if problems else 0)
