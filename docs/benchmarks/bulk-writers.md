# Benchmark — Bulk Item Writers

**Machine:** Windows 11, x64 (AVX2); databases in Docker on the same machine (4 CPUs, 4 GB)  
**Runtime:** .NET 10.0.16  
**Date:** 2026-12-31  
**Databases:** `postgres:16-alpine`, `mssql/server:2022-latest`

One `WriteAsync` call into an empty three-column table, against a real database.

| Database   | ChunkSize | EfCoreItemWriter | Bulk writer | Speedup | EF allocated | Bulk allocated |
|----------- |----------:|-----------------:|------------:|--------:|-------------:|---------------:|
| PostgreSQL | 100       |   9.6 ms         |   3.2 ms    | 3.0x    |    631 KB    |    22 KB       |
| PostgreSQL | 1,000     |  35.9 ms         |   9.6 ms    | 3.8x    |  5,875 KB    |   148 KB       |
| PostgreSQL | 5,000     | 161.8 ms         |  21.8 ms    | 7.4x    | 28,589 KB    |   710 KB       |
| SQL Server | 100       |  16.7 ms         |  13.0 ms    | 1.3x    |    597 KB    |    88 KB       |
| SQL Server | 1,000     |  62.2 ms         |  36.9 ms    | 1.7x    |  5,619 KB    |   718 KB       |
| SQL Server | 5,000     | 313.8 ms         | 115.1 ms    | 2.7x    | 28,034 KB    | 3,733 KB       |

The spread between runs is wide (standard deviation up to about 30% of the mean), so read the
speedups as approximate.

## Against the beta.5 targets

[beta5-baseline.md](beta5-baseline.md) was measured on SQLite on an M1 Mac. Neither bulk writer
runs on SQLite, so its timings are not comparable with these.

| Target | Result |
|---|---|
| Zero Gen1 GC at any chunk size | Met on both databases |
| 7x faster at 5,000 items | Met on PostgreSQL (7.4x), not on SQL Server (2.7x) |
| Under 5 ms at 5,000 items | Not met |
| Under 50 KB at any chunk size | Not met: allocation still grows with the chunk because each value is boxed. It is 40x lower than EF Core on PostgreSQL and 7.5x lower on SQL Server |

`SqlServerBulkItemWriter` allocates more because it buffers the chunk in a `DataTable`.

## Reproduce

Requires Docker.

```bash
dotnet run -c Release -f net10.0 --project tests/Conveyor.Batch.Benchmarks -- --filter '*BulkItemWriterBenchmarks*'
```
