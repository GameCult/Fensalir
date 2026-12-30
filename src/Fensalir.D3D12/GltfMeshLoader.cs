using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using SharpGLTF.Schema2;
using StbImageSharp;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

[StructLayout(LayoutKind.Sequential)]
public struct PbrVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector2 Uv;
}

[StructLayout(LayoutKind.Sequential)]
public struct PbrMaterialGpu
{
    public Vector4 BaseColorFactor;
    public Vector4 EmissiveFactorAndMetallic;
    public float RoughnessFactor;
    public float NormalScale;
    public uint BaseColorSrv;
    public uint MetallicRoughnessSrv;
    public uint NormalSrv;
    public uint EmissiveSrv;
    public uint DoubleSided;
    public uint Pad0;
}

[StructLayout(LayoutKind.Sequential)]
public struct PbrInstanceGpu
{
    public Matrix4x4 World;
    public Matrix4x4 NormalMatrix;
    public uint MaterialIndex;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
}

public readonly record struct PbrSubMesh(
    uint FirstIndex,
    uint IndexCount,
    uint MaterialIndex,
    Matrix4x4 LocalTransform);

/// <summary>
/// GPU-resident glTF 2.0 PBR mesh loaded via SharpGLTF.Core + StbImageSharp.
/// Owns default-heap vertex/index/material buffers and decoded RGBA8 PBR textures
/// registered in the shared <see cref="BindlessHeap"/>.
/// </summary>
public sealed class GltfGpuMesh : IDisposable
{
    private readonly BindlessHeap bindless;
    private readonly List<ID3D12Resource> resources = [];
    private readonly List<BindlessSrv> allocatedSrvs = [];

    internal GltfGpuMesh(
        BindlessHeap bindless,
        string name,
        BindlessSrv vertexSrv,
        BindlessSrv indexSrv,
        BindlessSrv materialSrv,
        IReadOnlyList<PbrSubMesh> subMeshes,
        Vector3 boundsMin,
        Vector3 boundsMax,
        List<ID3D12Resource> resources,
        List<BindlessSrv> allocatedSrvs)
    {
        this.bindless = bindless;
        Name = name;
        VertexSrv = vertexSrv;
        IndexSrv = indexSrv;
        MaterialSrv = materialSrv;
        SubMeshes = subMeshes;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        this.resources = resources;
        this.allocatedSrvs = allocatedSrvs;
    }

    public string Name { get; }
    public BindlessSrv VertexSrv { get; }
    public BindlessSrv IndexSrv { get; }
    public BindlessSrv MaterialSrv { get; }
    public IReadOnlyList<PbrSubMesh> SubMeshes { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public Vector3 Center => (BoundsMin + BoundsMax) * 0.5f;
    public float BoundingRadius => Vector3.Distance(BoundsMin, BoundsMax) * 0.5f;

    public void Dispose()
    {
        foreach (var srv in allocatedSrvs)
        {
            bindless.Free(srv);
        }

        allocatedSrvs.Clear();

        foreach (var resource in resources)
        {
            resource.Dispose();
        }

        resources.Clear();
    }
}

/// <summary>
/// Loads .glb/.gltf 2.0 assets into D3D12 default-heap buffers and bindless RGBA8 PBR textures.
/// Uploads synchronously via a temporary command list + fence wait during asset load (outside the render loop).
/// </summary>
public sealed unsafe class GltfMeshLoader
{
    private const uint InvalidBindless = uint.MaxValue;

    public static GltfGpuMesh LoadFromFile(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        string glbPath)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        ArgumentNullException.ThrowIfNull(bindless);
        if (!File.Exists(glbPath))
        {
            throw new FileNotFoundException($"glTF asset not found: {glbPath}", glbPath);
        }

        var vertices = new List<PbrVertex>();
        var indices = new List<uint>();
        var subMeshes = new List<PbrSubMesh>();
        var materialGpus = new List<PbrMaterialGpu>();
        var materialIndexMap = new Dictionary<Material, uint>();
        var textureSrvMap = new Dictionary<Image, uint>();

        var resources = new List<ID3D12Resource>();
        var uploadResources = new List<ID3D12Resource>();
        var allocatedSrvs = new List<BindlessSrv>();

        var device = fensalirDevice.Device;
        using var uploadAllocator = device.CreateCommandAllocator(CommandListType.Direct);
        using var uploadCmd = device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            uploadAllocator);
        uploadCmd.Name = $"Fensalir.GltfUpload.{Path.GetFileName(glbPath)}";
        var cmdClosed = false;

        try
        {
            var model = ModelRoot.Load(glbPath);
            var boundsMin = new Vector3(float.PositiveInfinity);
            var boundsMax = new Vector3(float.NegativeInfinity);

            uint GetOrCreateMaterial(Material? mat)
        {
            if (mat is not null && materialIndexMap.TryGetValue(mat, out var existing))
            {
                return existing;
            }

            var gpu = new PbrMaterialGpu
            {
                BaseColorFactor = Vector4.One,
                EmissiveFactorAndMetallic = new Vector4(0f, 0f, 0f, 0.25f),
                RoughnessFactor = 0.65f,
                NormalScale = 1.0f,
                BaseColorSrv = InvalidBindless,
                MetallicRoughnessSrv = InvalidBindless,
                NormalSrv = InvalidBindless,
                EmissiveSrv = InvalidBindless,
                DoubleSided = 0,
            };

            if (mat is not null)
            {
                gpu.DoubleSided = mat.DoubleSided ? 1u : 0u;
                var baseChannel = mat.FindChannel("BaseColor");
                if (baseChannel is not null)
                {
                    gpu.BaseColorFactor = baseChannel.Value.Color;
                    if (baseChannel.Value.Texture?.PrimaryImage is not null)
                    {
                        gpu.BaseColorSrv = GetOrUploadImage(baseChannel.Value.Texture.PrimaryImage);
                    }
                }

                var mrChannel = mat.FindChannel("MetallicRoughness");
                if (mrChannel is not null)
                {
                    var metallic = mrChannel.Value.GetFactor("MetallicFactor");
                    var roughness = mrChannel.Value.GetFactor("RoughnessFactor");
                    gpu.EmissiveFactorAndMetallic.W = metallic;
                    gpu.RoughnessFactor = roughness;
                    if (mrChannel.Value.Texture?.PrimaryImage is not null)
                    {
                        gpu.MetallicRoughnessSrv = GetOrUploadImage(mrChannel.Value.Texture.PrimaryImage);
                    }
                }

                var normalChannel = mat.FindChannel("Normal");
                if (normalChannel is not null)
                {
                    gpu.NormalScale = normalChannel.Value.GetFactor("NormalScale");
                    if (normalChannel.Value.Texture?.PrimaryImage is not null)
                    {
                        gpu.NormalSrv = GetOrUploadImage(normalChannel.Value.Texture.PrimaryImage);
                    }
                }

                var emissiveChannel = mat.FindChannel("Emissive");
                if (emissiveChannel is not null)
                {
                    var c = emissiveChannel.Value.Color;
                    gpu.EmissiveFactorAndMetallic.X = c.X;
                    gpu.EmissiveFactorAndMetallic.Y = c.Y;
                    gpu.EmissiveFactorAndMetallic.Z = c.Z;
                    if (emissiveChannel.Value.Texture?.PrimaryImage is not null)
                    {
                        gpu.EmissiveSrv = GetOrUploadImage(emissiveChannel.Value.Texture.PrimaryImage);
                    }
                }
            }

            var index = (uint)materialGpus.Count;
            materialGpus.Add(gpu);
            if (mat is not null)
            {
                materialIndexMap[mat] = index;
            }

            return index;
        }

        uint GetOrUploadImage(Image image)
        {
            if (textureSrvMap.TryGetValue(image, out var existing))
            {
                return existing;
            }

            var content = image.Content.Content;
            if (content.IsEmpty)
            {
                return InvalidBindless;
            }

            using var stream = new MemoryStream(content.ToArray(), writable: false);
            var decoded = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
            var width = (uint)Math.Max(1, decoded.Width);
            var height = (uint)Math.Max(1, decoded.Height);

            var texDesc = ResourceDescription.Texture2D(
                Format.R8G8B8A8_UNorm,
                width,
                height,
                arraySize: 1,
                mipLevels: 1,
                sampleCount: 1,
                sampleQuality: 0);

            var texResource = device.CreateCommittedResource(
                HeapType.Default,
                texDesc,
                ResourceStates.CopyDest);
            texResource.Name = $"Fensalir.GltfTex.{image.Name ?? textureSrvMap.Count.ToString()}";
            resources.Add(texResource);

            var rowBytes = (ulong)width * 4UL;
            var alignedRowPitch = (rowBytes + 255UL) & ~255UL;
            var uploadSize = alignedRowPitch * height;
            var uploadBuf = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(uploadSize),
                ResourceStates.GenericRead);
            uploadResources.Add(uploadBuf);

            var mapped = (byte*)uploadBuf.Map<byte>(0);
            try
            {
                var src = decoded.Data.AsSpan();
                for (var y = 0; y < (int)height; y++)
                {
                    src.Slice(y * (int)rowBytes, (int)rowBytes)
                        .CopyTo(new Span<byte>(mapped + y * (int)alignedRowPitch, (int)rowBytes));
                }
            }
            finally
            {
                uploadBuf.Unmap(0, null);
            }

            var srcLoc = new TextureCopyLocation(uploadBuf, new PlacedSubresourceFootPrint
            {
                Offset = 0,
                Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm, width, height, 1, (uint)alignedRowPitch),
            });
            var dstLoc = new TextureCopyLocation(texResource, 0);
            uploadCmd.CopyTextureRegion(dstLoc, 0, 0, 0, srcLoc, null);
            uploadCmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                texResource,
                ResourceStates.CopyDest,
                ResourceStates.PixelShaderResource));

            var srv = bindless.AllocateSrv(texResource, new ShaderResourceViewDescription
            {
                Format = Format.R8G8B8A8_UNorm,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
            });
            allocatedSrvs.Add(srv);
            textureSrvMap[image] = srv.Index;
            return srv.Index;
        }

        // Traverse scene nodes so node transforms are preserved.
        var nodes = model.DefaultScene?.VisualChildren ?? model.LogicalNodes;
        void VisitNode(SharpGLTF.Schema2.Node node)
        {
            if (IsNonRenderableHelperNode(node.Name))
            {
                return;
            }

            if (node.Mesh is not null)
            {
                var worldMatrix = node.WorldMatrix;
                foreach (var prim in node.Mesh.Primitives)
                {
                    var positions = prim.GetVertexAccessor("POSITION")?.AsVector3Array();
                    if (positions is null || positions.Count == 0)
                    {
                        continue;
                    }

                    var normals = prim.GetVertexAccessor("NORMAL")?.AsVector3Array();
                    var uvs = prim.GetVertexAccessor("TEXCOORD_0")?.AsVector2Array();
                    var primIndices = prim.GetIndices();
                    if (primIndices is null || primIndices.Count == 0)
                    {
                        continue;
                    }

                    var baseVertex = (uint)vertices.Count;
                    var firstIndex = (uint)indices.Count;
                    var matIndex = GetOrCreateMaterial(prim.Material);

                    for (var i = 0; i < positions.Count; i++)
                    {
                        var p = positions[i];
                        var worldP = Vector3.Transform(p, worldMatrix);
                        boundsMin = Vector3.Min(boundsMin, worldP);
                        boundsMax = Vector3.Max(boundsMax, worldP);

                        var n = normals is not null && i < normals.Count ? normals[i] : Vector3.UnitY;
                        var uv = uvs is not null && i < uvs.Count ? uvs[i] : Vector2.Zero;
                        vertices.Add(new PbrVertex { Position = p, Normal = n, Uv = uv });
                    }

                    foreach (var idx in primIndices)
                    {
                        indices.Add(baseVertex + idx);
                    }

                    subMeshes.Add(new PbrSubMesh(firstIndex, (uint)primIndices.Count, matIndex, worldMatrix));
                }
            }

            foreach (var child in node.VisualChildren)
            {
                VisitNode(child);
            }
        }

        foreach (var rootNode in nodes)
        {
            VisitNode(rootNode);
        }

        if (vertices.Count == 0 || indices.Count == 0 || subMeshes.Count == 0)
        {
            throw new InvalidOperationException($"glTF asset '{glbPath}' contains no drawable triangle geometry.");
        }

        if (materialGpus.Count == 0)
        {
            GetOrCreateMaterial(null);
        }

        var (vertexBuf, vertexSrv) = CreateStructuredBuffer(
            device, uploadCmd, bindless, CollectionsMarshal.AsSpan(vertices),
            resources, uploadResources, allocatedSrvs, $"Fensalir.GltfVB.{Path.GetFileName(glbPath)}");
        var (indexBuf, indexSrv) = CreateStructuredBuffer(
            device, uploadCmd, bindless, CollectionsMarshal.AsSpan(indices),
            resources, uploadResources, allocatedSrvs, $"Fensalir.GltfIB.{Path.GetFileName(glbPath)}");
        var (matBuf, matSrv) = CreateStructuredBuffer(
            device, uploadCmd, bindless, CollectionsMarshal.AsSpan(materialGpus),
            resources, uploadResources, allocatedSrvs, $"Fensalir.GltfMat.{Path.GetFileName(glbPath)}");
        _ = vertexBuf;
        _ = indexBuf;
        _ = matBuf;

        uploadCmd.Close();
        cmdClosed = true;
        fensalirDevice.DirectQueue.ExecuteCommandList(uploadCmd);
        fensalirDevice.WaitForIdle();

        foreach (var upload in uploadResources)
        {
            upload.Dispose();
        }
        uploadResources.Clear();

        return new GltfGpuMesh(
            bindless,
            Path.GetFileName(glbPath),
            vertexSrv,
            indexSrv,
            matSrv,
            subMeshes,
            boundsMin,
            boundsMax,
            resources,
            allocatedSrvs);
        }
        catch
        {
            if (!cmdClosed)
            {
                try { uploadCmd.Close(); } catch { }
            }

            foreach (var srv in allocatedSrvs)
            {
                bindless.Free(srv);
            }

            foreach (var upload in uploadResources)
            {
                upload.Dispose();
            }

            foreach (var resource in resources)
            {
                resource.Dispose();
            }

            throw;
        }
    }

    private static bool IsNonRenderableHelperNode(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var trimmed = name.Trim();
        return trimmed.Equals("Map Icon", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("map", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("collider", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("collision", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("collider", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("map_icon", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("map icon", StringComparison.OrdinalIgnoreCase);
    }

    private static (ID3D12Resource Buffer, BindlessSrv Srv) CreateStructuredBuffer<T>(
        ID3D12Device device,
        ID3D12GraphicsCommandList uploadCmd,
        BindlessHeap bindless,
        ReadOnlySpan<T> data,
        List<ID3D12Resource> resources,
        List<ID3D12Resource> uploadResources,
        List<BindlessSrv> allocatedSrvs,
        string name)
        where T : unmanaged
    {
        var stride = Unsafe.SizeOf<T>();
        var byteSize = (ulong)(stride * data.Length);
        var defaultBuf = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Buffer(byteSize),
            ResourceStates.CopyDest);
        defaultBuf.Name = name;
        resources.Add(defaultBuf);

        var uploadBuf = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(byteSize),
            ResourceStates.GenericRead);
        uploadResources.Add(uploadBuf);

        var mapped = (byte*)uploadBuf.Map<byte>(0);
        try
        {
            MemoryMarshal.AsBytes(data).CopyTo(new Span<byte>(mapped, (int)byteSize));
        }
        finally
        {
            uploadBuf.Unmap(0, null);
        }

        uploadCmd.CopyBufferRegion(defaultBuf, 0, uploadBuf, 0, byteSize);
        uploadCmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
            defaultBuf,
            ResourceStates.CopyDest,
            ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource));

        var srv = bindless.AllocateSrv(defaultBuf, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView
            {
                FirstElement = 0,
                NumElements = (uint)data.Length,
                StructureByteStride = (uint)stride,
            },
        });
        allocatedSrvs.Add(srv);
        return (defaultBuf, srv);
    }
}
