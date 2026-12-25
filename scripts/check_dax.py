"""Run the Power BI measures in Analysis Services and compare them with SQL.

    python scripts/check_dax.py --out results/dax_check.json

Needs Windows with SQL Server Analysis Services in tabular mode on the warehouse's server. It is
the same formula engine that Power BI uses. The model comes from powerbi/model.bim. Only the data
source changes: tables are imported through a SQL query instead of DirectQuery.
"""

from __future__ import annotations

import argparse
import json
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from powerbi.dax_parity.measures import MEASURE_NAMES, sql_measures  # noqa: E402
from ssis_runtime import db  # noqa: E402

VIEWS = {"fact_inventory_snapshot": "vw_stockouts", "audit_load_health": "vw_load_health"}
CONTEXTS = {
    "everything": {},
    "one month": {"year": 2024, "month": 2},
    "one region": {"region": "West"},
    "one year": {"year": 2024},
}
COLUMNS = {"year": "dim_date[year]", "month": "dim_date[month]", "region": "dim_store[region]"}
SERVICE = "NT SERVICE\\MSSQLServerOLAPService"


def import_model() -> str:
    """The TMSL command that creates the model with imported tables."""
    model = json.loads((ROOT / "powerbi" / "model.bim").read_text(encoding="utf-8"))["model"]
    model.pop("defaultPowerBIDataSourceVersion")
    model["dataSources"] = [{
        "name": "warehouse",
        "connectionString": "Provider=MSOLEDBSQL;Data Source=localhost;Initial Catalog=RetailMart;Integrated Security=SSPI",
        "impersonationMode": "impersonateServiceAccount",
    }]
    for table in model["tables"]:
        name = table["name"]
        columns = ", ".join(c["sourceColumn"] for c in table["columns"])
        query = f"SELECT {columns} FROM dw.{VIEWS.get(name, name)}"
        table["partitions"] = [
            {"name": name, "mode": "import", "source": {"type": "query", "query": query, "dataSource": "warehouse"}}]
    database = {"name": "RetailMart", "compatibilityLevel": 1600, "model": model}
    return json.dumps({"createOrReplace": {"object": {"database": "RetailMart"}, "database": database}})


def dax(context: dict) -> str:
    values = ", ".join(f'"{name}", [{name}]' for name in MEASURE_NAMES)
    filters = "".join(
        f", {COLUMNS[key]} = " + (f'"{value}"' if isinstance(value, str) else str(value)) for key, value in context.items())
    return f"EVALUATE CALCULATETABLE(ROW({values}){filters})"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    with db.get_connection() as conn:
        db.execute(conn, f"IF SUSER_ID('{SERVICE}') IS NULL CREATE LOGIN [{SERVICE}] FROM WINDOWS")
        db.execute(conn, f"IF USER_ID('{SERVICE}') IS NULL CREATE USER [{SERVICE}]")
        db.execute(conn, f"ALTER ROLE db_datareader ADD MEMBER [{SERVICE}]")
    refresh = json.dumps({"refresh": {"type": "full", "objects": [{"database": "RetailMart"}]}})
    with tempfile.TemporaryDirectory() as folder:
        path = Path(folder) / "statements.json"
        path.write_text(json.dumps([import_model(), refresh, *map(dax, CONTEXTS.values())]), encoding="utf-8")
        run = subprocess.run(
            ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(ROOT / "powerbi" / "run_dax.ps1"), "-File", str(path)],
            capture_output=True, text=True, check=False)
    if run.returncode or not run.stdout.strip():
        print(run.stdout + run.stderr)
        return 1
    report, wrong = {}, 0
    for (label, context), row in zip(CONTEXTS.items(), json.loads(run.stdout), strict=True):
        found = {key.strip("[]"): value for key, value in row.items()}
        expected = sql_measures(**context)
        report[label] = {}
        for name in MEASURE_NAMES:
            want = None if expected[name] is None else float(expected[name])
            have = found[name]
            same = want == have if None in (want, have) else abs(want - have) <= max(0.0001, abs(want) * 1e-6)
            wrong += not same
            report[label][name] = {"dax": have, "sql": want, "same": same}
            if not same:
                print(f"{label}: {name}: DAX {have}, SQL {want}")
    print(f"{sum(map(len, report.values())) - wrong} of {sum(map(len, report.values()))} values are the same")
    if args.out:
        args.out.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    return int(wrong > 0)


if __name__ == "__main__":
    sys.exit(main())
