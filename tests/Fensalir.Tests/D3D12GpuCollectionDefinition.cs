namespace Fensalir.Tests;

/// <summary>
/// D3D12 tests share the process-global debug layer / GBV state and GPU adapter,
/// so run them sequentially rather than in parallel across threads.
/// </summary>
[CollectionDefinition("D3D12Gpu", DisableParallelization = true)]
public sealed class D3D12GpuCollectionDefinition;
