# SSISRetailMart

A retail data warehouse on SQL Server 2022, loaded from store, sales and product files by five SSIS package definitions (`.dtsx`).
An Airflow DAG runs the packages, checks the data and stops the load when a check fails.
A Power BI model and its measures sit on top.

Environment: everything below ran on one Apple M3 laptop with SQL Server in Docker. **The packages have never run in Microsoft SSIS.** `ssis_runtime/` is a small test harness in Python that reads the package XML and runs the parts of SSIS these packages use, so that they can be tested in CI on Linux.

```
store file, daily sales CSVs, product JSON -> .dtsx packages -> staging -> T-SQL -> star schema -> Power BI model
                                              (Python harness)               |
                                                                  audit and data-quality tables
```

## Results

| Measure | Value |
|---|---:|
| Sales rows loaded | 717,120 of 720,000 |
| Rows rejected and kept in `audit.failed_rows` | 2,883 |
| Products, and versions of them (SCD Type 2) | 5,000 / 5,120 |
| Source and target checksums that match | 4 of 4 |
| Data-quality checks passed | 7 of 7 |
| Rejects as a share of rows read | 0.40% |

| Step | Time |
|---|---:|
| Full load, all five packages | 540 s |
| of which reading the sales CSVs | 499 s (1,442 rows/s) |
| Loading the fact table again, nothing new | 10.3 s, 0 rows inserted |
| Inserting the facts with indexes on | 10.8 s (66,511 rows/s) |
| Inserting the facts with indexes off | 2.3 s (309,504 rows/s) |

The CSV time is the speed of the Python harness, not of SSIS. SQL Server also ran under x86 emulation.

Sources: [metrics](results/metrics.md), [benchmarks](results/benchmarks.md), [load health](results/load_health.json).

## What has been checked

| Checked | Not checked |
|---|---|
| All five packages in the harness against SQL Server, and 43 tests | The packages in SSIS, with `dtexec` or in Visual Studio |
| Type 2 history, repeated loads and redirected bad rows | |
| The Airflow DAG, run once locally from start to end | Airflow with more than one worker |
| 14 measures: a Python version matches a T-SQL version | The DAX itself, and the model in Power BI |

## How to run

Needs Docker and Python 3.11.

```bash
make venv
cp .env.example .env
make up        # SQL Server on port 11433
make seed db-init etl
bash airflow/airflow_local.sh 2024-06-03
.venv/bin/python -m pytest -q
```

On Windows with SSIS, `_dtexec_command` in `airflow/dags/retail_mart_etl.py` is the only place that calls the harness. The [runbook](docs/RUNBOOK.md) and [data dictionary](docs/DATA_DICTIONARY.md) have the details.

## Limitations

- The data is generated: 90 days, 200 stores and 5,000 products. There is no earlier year, so year-over-year measures are empty.
- The harness supports only the components used here. Passing in it does not prove that a package is valid for SSIS.
- The report is a layout description, not a `.pbix` file.
- Airflow runs with SQLite on one computer.

## What I learned

- A harness that reads the real package files makes ETL testable in CI, but it only tests my reading of SSIS. I need a run in the real tool before I can say the packages work.
- Dropping the indexes made the fact insert 4.7 times faster. That pays off for a full load; the indexes have to be rebuilt afterwards.
- Keeping rejected rows with a reason made it easy to explain why 2,880 sales rows are missing.
