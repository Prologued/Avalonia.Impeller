using Xunit;

// Process-static selectors, probe caches, environment variables and the
// shared GLES context are touched by several test classes. The monorepo used
// per-class collections; the standalone suite is small enough to serialize the
// whole assembly so the Linux and Windows runs have the same ordering contract.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
