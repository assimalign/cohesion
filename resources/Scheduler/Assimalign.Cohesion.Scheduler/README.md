# Assimalign.Cohesion.Scheduler

The Scheduler root defines the job, schedule, and provider contracts. Declare work with `AddJob`, then bind the returned `IScheduleJob` through a trigger package.

Each `ISchedule` controls when its occurrences run. The shared `Schedule<TContext>` base executes enabled jobs sequentially within each occurrence.

See [design](docs/DESIGN.md) and [overview](docs/OVERVIEW.md).
