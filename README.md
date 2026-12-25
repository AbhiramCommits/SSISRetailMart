# SSISRetailMart

A retail data warehouse on SQL Server 2022, loaded from store, sales and product files by five SSIS packages.
A SQL Server Agent job runs them every night from the SSIS catalog, and a Power BI model with 14 measures sits on top.
`ssis_runtime/` is a small Python test harness that follows the same rules, so the load can be tested in CI on Linux.

**Measured on:** SQL Server 2022 Developer with Integration Services and Analysis Services, on a 4-vCPU Windows Server 2022 machine. The CI harness and Airflow ran on an Apple M3 laptop with SQL Server in Docker.

```
store file, daily sales CSVs, product JSON -> SSIS packages -> staging -> T-SQL -> star schema -> Power BI model
                                                                             |
                                                                 audit and data-quality tables
```

## Results

### The packages in SSIS

| Package | Rows read | Rejected | Time with `dtexec` |
|---|---:|---:|---:|
| LoadStores | 203 | 3 | 0.2 s |
| LoadProductsRest | 5,120 | 0 | 1.5 s |
| LoadSalesCsv, 90 files | 720,000 | 2,880 | 74.9 s |
| LoadDimensions | | | 4.7 s |
| LoadFactSales, with inventory and audit checks | | | 37.2 s |

- 717,120 sales reached the fact table. All four checksums match the staging table.
- The catalog job then loaded the same files again as a new batch: 1 minute 52 seconds, no fact row added twice.
- With a missing file, `dtexec` returns 1 and the batch is marked FAILED.

| Why rows were rejected | Rows |
|---|---:|
| Quantity is not a number | 960 |
| Negative price | 960 |
| Product is not in the product file | 960 |
| Store line has the wrong length, no region or an impossible date | 3 |

### SSIS against the Python harness

Same files, same server, compared in every column by [`scripts/compare_runs.py`](scripts/compare_runs.py):

| Table | Rows | Difference |
|---|---:|---|
| `dw.fact_sales` | 717,120 | none |
| `dw.fact_inventory_snapshot` | 714,245 | none |
| `dw.dim_store` | 201 | none |
| `dw.dim_product` | 5,121 | only `row_hash`: the two build the hashed text differently, and find the same 120 changes |
| Staging tables | 722,440 | only `row_hash` |
| `audit.failed_rows` | 2,883 | same rows, described in different words |

SSIS read the sales files in 75 seconds. The harness needs 777 seconds, because it inserts rows with plain SQL statements.

### Power BI measures

The 14 measures ran in Analysis Services, the engine Power BI uses, for four filters: everything, one month, one region
and one year. **All 56 values match SQL.** The first run matched only 41 and showed four wrong formulas, described below.

### Index test

On the laptop, under x86 emulation:

| Step | Time |
|---|---:|
| Inserting the facts with indexes on | 10.8 s (66,511 rows/s) |
| Inserting the facts with indexes off | 2.3 s (309,504 rows/s) |

Sources: [SSIS run and catalog report](results/ssis_run.json), [SSIS against the harness](results/ssis_vs_harness.json), [harness run](results/harness_on_windows.json), [measures](results/dax_check.json), [benchmarks](results/benchmarks.md).

## What has been checked

| Checked | Not checked |
|---|---|
| The packages in SSIS: `dtexec`, catalog with an environment, SQL Server Agent job | Opening the project in Visual Studio |
| The harness against SSIS, and in CI with the test suite | |
| All 14 measures in Analysis Services | The report pages in Power BI Desktop, and DirectQuery |
| Type 2 history, repeated loads and redirected bad rows | |
| The Airflow DAG, run once locally with the harness | Airflow calling SSIS |

## How to run

On Windows with SQL Server 2022 (Database Engine and Integration Services), in an administrator PowerShell:

```powershell
python data\generator\gen_sources.py
.\ssis\run_real_ssis.ps1 -Step Database
.\ssis\run_real_ssis.ps1 -Step Build     # writes ssis\packages\*.dtsx and RetailMart.ispac
.\ssis\run_real_ssis.ps1 -Step Run
.\ssis\run_real_ssis.ps1 -Step Deploy    # catalog, environment and nightly job
```

The packages are written in C# with the SSIS object model ([`ssis/build/BuildPackages.cs`](ssis/build/BuildPackages.cs)),
because the designer's XML is hard to review.

The harness, on any computer with Docker and Python 3.11:

```bash
make venv
cp .env.example .env
make up        # SQL Server on port 11433
make seed db-init etl
bash airflow/airflow_local.sh 2024-06-03
.venv/bin/python -m pytest -q
```

The [runbook](docs/RUNBOOK.md) and [data dictionary](docs/DATA_DICTIONARY.md) have the details.

## Limitations

- The data is generated: 90 days, 200 stores and 5,000 products. There is no earlier year, so the year-over-year measures are empty and only checked for that.
- The harness reads its own simplified package files in `ssis_runtime/packages/`, not the real ones. A change to a rule has to be made in both.
- SSIS has no JSON source. SQL Server reads the product files, so its service account needs access to the folder.
- The report is a layout description, not a `.pbix` file.

## What I learned

- **My first packages weren't SSIS packages.** I had tested them only with my own harness, which accepted a file format that real SSIS can't load. I had to build them again.
- **Valid in memory is not valid on disk.** The packages passed validation while I was building them and failed after saving, because two properties weren't marked as holding column IDs. The build now loads the saved project and validates it again.
- **Two versions can agree and both miss the bug.** My SQL and Python versions of the measures matched, but the DAX itself had never run. It counted the "unknown" product as active, used one average price for every product, and left month-to-date sales empty.
- Dropping the indexes made the fact insert 4.7 times faster. That pays off for a full load; the indexes have to be rebuilt afterwards.
- Keeping rejected rows with a reason made it easy to explain why 2,880 sales rows are missing.
