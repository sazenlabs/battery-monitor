// RulesStore applies the protected-name list to ProcessControl's process-wide static list, so tests that build a store
// would otherwise overwrite each other's list when run in parallel.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
