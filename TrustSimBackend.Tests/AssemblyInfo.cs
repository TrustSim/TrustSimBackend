using Xunit;
// PostgreSQL fixtures share one explicitly isolated base database. Cross-context concurrency
// remains explicit inside individual tests; collection parallelism must not race extension DDL.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
