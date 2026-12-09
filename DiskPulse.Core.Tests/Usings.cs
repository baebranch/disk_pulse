global using Xunit;

// Some tests redirect the shared storage folder (ScanCacheStore.StorageDirectoryOverride), which AppLog and the
// stores read globally, so tests in this assembly must not run in parallel with each other.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
