"""Compare two copies of the warehouse row by row, for example real SSIS and the Python harness.

    python scripts/compare_runs.py RetailMart_ssis RetailMart --out results/ssis_vs_harness.json

Both databases must be on the same server. Generated keys, load times and batch IDs are left out,
and fact rows are compared by SKU and store code. Counts rows found on one side only, per table
and then per column.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from ssis_runtime import db  # noqa: E402

FACT = "{db}.dw.%s f JOIN {db}.dw.dim_product p ON p.product_sk = f.product_sk JOIN {db}.dw.dim_store s ON s.store_sk = f.store_sk"
# table: (FROM clause, key columns, other columns)
TABLES = {
    "stg.stores_raw": (
        "{db}.stg.stores_raw", ["store_code"],
        ["source_file", "row_num", "store_name", "region", "country", "open_date_raw", "clean_store_code",
         "clean_store_name", "clean_region", "open_date", "is_valid"]),
    "stg.products_raw": (
        "{db}.stg.products_raw", ["sku", "effective_date"],
        ["source_file", "row_num", "name", "category", "subcategory", "brand", "list_price", "is_active", "row_hash"]),
    "stg.sales_raw": (
        "{db}.stg.sales_raw", ["txn_id"],
        ["source_file", "row_num", "txn_ts_raw", "store_code", "sku", "qty_raw", "unit_price_raw", "discount_pct_raw",
         "channel", "qty", "unit_price", "discount_pct", "date_key", "gross_amount", "discount_amount", "net_amount",
         "is_valid"]),
    "dw.dim_store": ("{db}.dw.dim_store", ["store_code"], ["store_name", "region", "country", "open_date", "is_unknown"]),
    "dw.dim_product": (
        "{db}.dw.dim_product", ["sku", "valid_from"],
        ["name", "category", "subcategory", "brand", "list_price", "is_active", "valid_to", "is_current", "row_hash"]),
    "dw.fact_sales": (
        FACT % "fact_sales", ["f.txn_id"],
        ["f.date_key", "p.sku", "p.valid_from", "s.store_code", "f.qty", "f.unit_price", "f.discount_pct",
         "f.gross_amount", "f.discount_amount", "f.net_amount", "f.channel"]),
    "dw.fact_inventory_snapshot": (
        FACT % "fact_inventory_snapshot", ["f.date_key", "p.sku", "p.valid_from", "s.store_code"],
        ["f.on_hand_qty", "f.is_stockout"]),
    "audit.failed_rows": ("{db}.audit.failed_rows", ["package_name"], ["component", "error_code", "raw_row"]),
}


def compare(conn, left: str, right: str, source: str, columns: list[str]) -> tuple[int, int]:
    """Rows only in left and only in right. EXCEPT ignores duplicates, so add a count per row."""
    def rows(name: str) -> str:
        chosen = ", ".join(columns)
        return f"SELECT {chosen}, COUNT_BIG(*) AS n FROM {source.format(db=name)} GROUP BY {chosen}"

    def only(a: str, b: str) -> int:
        return db.scalar(conn, f"SELECT COUNT_BIG(*) FROM ({rows(a)} EXCEPT {rows(b)}) AS d")

    return only(left, right), only(right, left)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("left")
    parser.add_argument("right")
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    report: dict[str, dict] = {}
    with db.get_connection("master") as conn:
        for table, (source, keys, others) in TABLES.items():
            counts = [db.scalar(conn, f"SELECT COUNT_BIG(*) FROM {source.format(db=name)}")
                      for name in (args.left, args.right)]
            different = compare(conn, args.left, args.right, source, keys + others)
            columns = {}
            if any(different):
                for column in others:
                    found = compare(conn, args.left, args.right, source, [*keys, column])
                    if any(found):
                        columns[column] = found
            report[table] = {"rows": counts, "rows_on_one_side_only": different, "columns_that_differ": columns}
            print(table, json.dumps(report[table]))
    if args.out:
        args.out.write_text(
            json.dumps({"left": args.left, "right": args.right, "tables": report}, indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
