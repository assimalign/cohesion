# Does the partitioned lock table (#1544) help whole transactions on a computer with more cores?

This branch is only for the measurement. Compare commit `1c42b7bb804b` (lock table in 16 partitions) with its parent `e1f14d7cfa15` (one table, one monitor). They differ in `Transactions/src` only. From the root of a checkout of this branch, in PowerShell, with nothing else running:

```powershell
$t = 'resources/Database/Assimalign.Cohesion.Database.Transactions'; $p = "$t/samples/LockTableMeasure/LockTableMeasure.csproj"
dotnet build build/Tasks/Assimalign.Cohesion.Build.Tasks.csproj -c Release
dotnet build $p -c Release -o _out/measure/new
git checkout e1f14d7cfa15 -- "$t/src"; dotnet build $p -c Release -o _out/measure/old; git checkout HEAD -- "$t/src"
dotnet _out/measure/new/LockTableMeasure.dll compare _out/measure/old _out/measure/new 9 1,2,4,8,12
```

The last line takes about 12 minutes: 9 rounds, old and new in turns, every measurement a process of its own. It prints one table with the median, the least and the most of each. The workloads are one updated row (`sql-memory`, `sql-durable`, `kv-memory`), 50 updated rows (`write50-memory`), 50 rows locked with `SELECT ... FOR UPDATE` (`lock50-memory`) and the lock calls alone (`locks-only`). One workload alone: `dotnet _out/measure/new/LockTableMeasure.dll run sql-memory 700 1,2,4,8,12` prints the sessions and thousand transactions per second.
