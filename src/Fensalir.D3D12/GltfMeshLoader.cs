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

[Flags]
public enum PbrMaterialFlags : uint
{
    None = 0u,
    Cloth = 1u << 0,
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
    public uint AlphaMode;
    public float AlphaCutoff;
    public uint MaterialFlags;
    public uint SheenColorRoughnessPacked;
    public float ClothWrapSubsurface;

    public static uint PackClothSheen(Vector3 linearRgb, float roughness) =>
        (uint)Math.Clamp((int)MathF.Round(linearRgb.X * 255f), 0, 255)
        | ((uint)Math.Clamp((int)MathF.Round(linearRgb.Y * 255f), 0, 255) << 8)
        | ((uint)Math.Clamp((int)MathF.Round(linearRgb.Z * 255f), 0, 255) << 16)
        | ((uint)Math.Clamp((int)MathF.Round(Math.Clamp(roughness, 0.07f, 1f) * 255f), 0, 255) << 24);
}

public readonly record struct GltfMaterialInfo(
    uint MaterialIndex,
    string Name,
    uint AlphaMode,
    bool DoubleSided,
    float RoughnessMean,
    float MetallicHighFraction);

public delegate void GltfMaterialConfigurator(in GltfMaterialInfo info, ref PbrMaterialGpu gpu);

[StructLayout(LayoutKind.Sequential)]
public struct PbrInstanceGpu
{
    public Matrix4x4 World;
    public Matrix4x4 PrevWorld;
    public Matrix4x4 NormalMatrix;
    public uint MaterialIndex;
    public uint VerseMask;
    public uint Pad1;
    public uint Pad2;
}

public readonly record struct PbrSubMesh(
    uint FirstIndex,
    uint IndexCount,
    uint MaterialIndex,
    Matrix4x4 LocalTransform,
    bool DoubleSided = false,
    uint AlphaMode = 0);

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

public sealed class DecodedGltfTexture
{
    internal DecodedGltfTexture(
        string name,
        uint width,
        uint height,
        uint mipCount,
        bool isSrgb,
        List<(byte[] Data, int Width, int Height)> mips)
    {
        Name = name;
        Width = width;
        Height = height;
        MipCount = mipCount;
        IsSrgb = isSrgb;
        Mips = mips;
    }

    public string Name { get; }
    public uint Width { get; }
    public uint Height { get; }
    public uint MipCount { get; }
    public bool IsSrgb { get; }
    public IReadOnlyList<(byte[] Data, int Width, int Height)> Mips { get; }
}

public sealed class DecodedGltfAsset
{
    internal DecodedGltfAsset(
        string name,
        List<PbrVertex> vertices,
        List<uint> indices,
        List<PbrMaterialGpu> materials,
        List<PbrSubMesh> subMeshes,
        List<DecodedGltfTexture> textures,
        Vector3 boundsMin,
        Vector3 boundsMax)
    {
        Name = name;
        Vertices = vertices;
        Indices = indices;
        Materials = materials;
        SubMeshes = subMeshes;
        Textures = textures;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
    }

    public string Name { get; }
    public IReadOnlyList<PbrVertex> Vertices { get; }
    public IReadOnlyList<uint> Indices { get; }
    public IReadOnlyList<PbrMaterialGpu> Materials { get; }
    public IReadOnlyList<PbrSubMesh> SubMeshes { get; }
    public IReadOnlyList<DecodedGltfTexture> Textures { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
}

/// <summary>
/// Loads .glb/.gltf 2.0 assets into D3D12 default-heap buffers and bindless RGBA8 PBR textures.
/// Supports CPU-only <see cref="DecodeFromFile"/> on background threads followed by fast
/// <see cref="UploadToGpu"/> on the D3D12 thread.
/// </summary>
public sealed unsafe class GltfMeshLoader
{
    private const uint InvalidBindless = uint.MaxValue;

    public static GltfGpuMesh LoadFromFile(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        string glbPath)
    {
        var decoded = DecodeFromFile(glbPath);
        return UploadToGpu(fensalirDevice, bindless, decoded);
    }

    /// <summary>
    /// CPU-only glTF 2.0 decode + RGBA8 mip-pyramid generation.
    /// Zero D3D12 calls; safe to invoke on a background worker thread.
    /// </summary>
    public static DecodedGltfAsset DecodeFromFile(
        string glbPath,
        GltfMaterialConfigurator? configureMaterial = null)
    {
        if (!File.Exists(glbPath))
        {
            throw new FileNotFoundException($"glTF asset not found: {glbPath}", glbPath);
        }

        var vertices = new List<PbrVertex>();
        var indices = new List<uint>();
        var subMeshes = new List<PbrSubMesh>();
        var materialGpus = new List<PbrMaterialGpu>();
        var textures = new List<DecodedGltfTexture>();
        var materialIndexMap = new Dictionary<Material, uint>();
        var materialFlagsMap = new Dictionary<uint, (bool DoubleSided, uint AlphaMode)>();
        var textureIndexMap = new Dictionary<(Image Image, bool IsSrgb, bool IsNormalMap), uint>();

        var model = ModelRoot.Load(glbPath);
        var boundsMin = new Vector3(float.PositiveInfinity);
        var boundsMax = new Vector3(float.NegativeInfinity);

        uint GetOrDecodeImage(Image image, bool isSrgb, bool isNormalMap)
        {
            var key = (image, isSrgb, isNormalMap);
            if (textureIndexMap.TryGetValue(key, out var existing))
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
            var mipCount = ComputeMipCount(width, height);
            var mips = GenerateMipChain(decoded.Data, (int)width, (int)height, (int)mipCount, isSrgb, isNormalMap);

            var texIndex = (uint)textures.Count;
            textures.Add(new DecodedGltfTexture(
                image.Name ?? texIndex.ToString(),
                width,
                height,
                mipCount,
                isSrgb,
                mips));
            textureIndexMap[key] = texIndex;
            return texIndex;
        }

        uint GetOrCreateMaterial(Material? mat)
        {
            if (mat is not null && materialIndexMap.TryGetValue(mat, out var existing))
            {
                return existing;
            }

            var gpu = new PbrMaterialGpu
            {
                BaseColorFactor = Vector4.One,
                EmissiveFactorAndMetallic = new Vector4(0f, 0f, 0f, 1.0f),
                RoughnessFactor = 1.0f,
                NormalScale = 1.0f,
                BaseColorSrv = InvalidBindless,
                MetallicRoughnessSrv = InvalidBindless,
                NormalSrv = InvalidBindless,
                EmissiveSrv = InvalidBindless,
                DoubleSided = 0,
                AlphaMode = 0,
                AlphaCutoff = 0.5f,
            };

            if (mat is not null)
            {
                gpu.DoubleSided = mat.DoubleSided ? 1u : 0u;
                // Meta Product-Scope Fork: Fensalir deliberately keeps AlphaMode.BLEND in the opaque
                // PBR pass (no separate transparent/OIT sorting pass in S2a); BLEND materials retain
                // AlphaMode = 2u so shadow/depth prepasses skip them while main pass shades opaque.
                gpu.AlphaMode = mat.Alpha switch
                {
                    SharpGLTF.Schema2.AlphaMode.MASK => 1u,
                    SharpGLTF.Schema2.AlphaMode.BLEND => 2u,
                    _ => 0u,
                };
                gpu.AlphaCutoff = mat.AlphaCutoff;
                var baseChannel = mat.FindChannel("BaseColor");
                if (baseChannel is not null)
                {
                    gpu.BaseColorFactor = baseChannel.Value.Color;
                    if (baseChannel.Value.Texture?.PrimaryImage is not null)
                    {
                        gpu.BaseColorSrv = GetOrDecodeImage(baseChannel.Value.Texture.PrimaryImage, isSrgb: true, isNormalMap: false);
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
                        gpu.MetallicRoughnessSrv = GetOrDecodeImage(mrChannel.Value.Texture.PrimaryImage, isSrgb: false, isNormalMap: false);
                    }
                }

                var normalChannel = mat.FindChannel("Normal");
                if (normalChannel is not null)
                {
                    gpu.NormalScale = normalChannel.Value.GetFactor("NormalScale");
                    if (normalChannel.Value.Texture?.PrimaryImage is not null)
                    {
                        gpu.NormalSrv = GetOrDecodeImage(normalChannel.Value.Texture.PrimaryImage, isSrgb: false, isNormalMap: true);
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
                        gpu.EmissiveSrv = GetOrDecodeImage(emissiveChannel.Value.Texture.PrimaryImage, isSrgb: true, isNormalMap: false);
                    }
                }

                // Parse glTF KHR_materials_sheen extension if present.
                var sheenColorChannel = mat.FindChannel("SheenColor");
                var sheenRoughChannel = mat.FindChannel("SheenRoughness");
                if (sheenColorChannel is not null || sheenRoughChannel is not null)
                {
                    var sc = sheenColorChannel?.Color ?? Vector4.Zero;
                    var sr = sheenRoughChannel?.GetFactor("RoughnessFactor") ?? 0.5f;
                    if (sc.X > 0f || sc.Y > 0f || sc.Z > 0f)
                    {
                        gpu.MaterialFlags |= (uint)PbrMaterialFlags.Cloth;
                        gpu.SheenColorRoughnessPacked = PbrMaterialGpu.PackClothSheen(new Vector3(sc.X, sc.Y, sc.Z), sr);
                        gpu.ClothWrapSubsurface = 0.0f;
                    }
                }
            }

            var index = (uint)materialGpus.Count;
            if (configureMaterial is not null)
            {
                ComputeMaterialStats(
                    gpu,
                    textures,
                    out var roughMean,
                    out var metallicHighFrac);
                var info = new GltfMaterialInfo(
                    index,
                    mat?.Name ?? string.Empty,
                    gpu.AlphaMode,
                    gpu.DoubleSided != 0u,
                    roughMean,
                    metallicHighFrac);
                configureMaterial(in info, ref gpu);
            }

            materialGpus.Add(gpu);
            materialFlagsMap[index] = (gpu.DoubleSided != 0u, gpu.AlphaMode);
            if (mat is not null)
            {
                materialIndexMap[mat] = index;
            }

            return index;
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
                    if (prim.DrawPrimitiveType != PrimitiveType.TRIANGLES)
                    {
                        throw new NotSupportedException(
                            $"glTF primitive mode '{prim.DrawPrimitiveType}' in '{glbPath}' is not supported; only PrimitiveType.TRIANGLES is supported.");
                    }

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
                    if (primIndices.Count % 3 != 0)
                    {
                        throw new InvalidDataException(
                            $"glTF triangle primitive in '{glbPath}' has {primIndices.Count} indices, which is not a multiple of 3.");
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

                    var (isDoubleSided, alphaMode) = materialFlagsMap[matIndex];
                    subMeshes.Add(new PbrSubMesh(firstIndex, (uint)primIndices.Count, matIndex, worldMatrix, isDoubleSided, alphaMode));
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

        return new DecodedGltfAsset(
            Path.GetFileName(glbPath),
            vertices,
            indices,
            materialGpus,
            subMeshes,
            textures,
            boundsMin,
            boundsMax);
    }

    /// <summary>
    /// Creates and uploads a procedural GPU PBR mesh from caller-supplied vertices, indices, and material.
    /// </summary>
    public static GltfGpuMesh CreateProcedural(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        string name,
        ReadOnlySpan<PbrVertex> vertices,
        ReadOnlySpan<uint> indices,
        PbrMaterialGpu material,
        bool doubleSided = false)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        ArgumentNullException.ThrowIfNull(bindless);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (vertices.IsEmpty)
        {
            throw new ArgumentException("Procedural mesh requires at least one vertex.", nameof(vertices));
        }
        if (indices.IsEmpty)
        {
            throw new ArgumentException("Procedural mesh requires at least one index.", nameof(indices));
        }

        var boundsMin = new Vector3(float.MaxValue);
        var boundsMax = new Vector3(float.MinValue);
        var vertexList = new List<PbrVertex>(vertices.Length);
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            vertexList.Add(v);
            boundsMin = Vector3.Min(boundsMin, v.Position);
            boundsMax = Vector3.Max(boundsMax, v.Position);
        }

        var indexList = new List<uint>(indices.Length);
        for (var i = 0; i < indices.Length; i++)
        {
            indexList.Add(indices[i]);
        }

        var resolvedDoubleSided = doubleSided || material.DoubleSided != 0u;
        material.DoubleSided = resolvedDoubleSided ? 1u : 0u;

        var decoded = new DecodedGltfAsset(
            name,
            vertexList,
            indexList,
            [material],
            [new PbrSubMesh(0u, (uint)indices.Length, 0u, Matrix4x4.Identity, resolvedDoubleSided, material.AlphaMode)],
            [],
            boundsMin,
            boundsMax);
        return UploadToGpu(fensalirDevice, bindless, decoded);
    }

    /// <summary>
    /// Uploads a previously decoded glTF asset to D3D12 default-heap buffers and bindless textures.
    /// </summary>
    public static GltfGpuMesh UploadToGpu(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        DecodedGltfAsset decoded)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        ArgumentNullException.ThrowIfNull(bindless);
        ArgumentNullException.ThrowIfNull(decoded);

        var resources = new List<ID3D12Resource>();
        var uploadResources = new List<ID3D12Resource>();
        var allocatedSrvs = new List<BindlessSrv>();

        var device = fensalirDevice.Device;
        using var uploadAllocator = device.CreateCommandAllocator(CommandListType.Direct);
        using var uploadCmd = device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            uploadAllocator);
        uploadCmd.Name = $"Fensalir.GltfUpload.{decoded.Name}";
        var cmdClosed = false;

        try
        {
            var texSrvIndices = new uint[decoded.Textures.Count];
            for (var ti = 0; ti < decoded.Textures.Count; ti++)
            {
                var tex = decoded.Textures[ti];
                var format = tex.IsSrgb ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm;

                var texDesc = ResourceDescription.Texture2D(
                    format,
                    tex.Width,
                    tex.Height,
                    arraySize: 1,
                    mipLevels: (ushort)tex.MipCount,
                    sampleCount: 1,
                    sampleQuality: 0);

                var texResource = device.CreateCommittedResource(
                    HeapType.Default,
                    texDesc,
                    ResourceStates.CopyDest);
                texResource.Name = $"Fensalir.GltfTex.{tex.Name}";
                resources.Add(texResource);

                var footprints = new PlacedSubresourceFootPrint[tex.MipCount];
                ulong uploadCursor = 0;
                for (var mip = 0; mip < tex.Mips.Count; mip++)
                {
                    var (_, mw, mh) = tex.Mips[mip];
                    var rowBytes = (ulong)mw * 4UL;
                    var alignedRowPitch = (rowBytes + 255UL) & ~255UL;
                    uploadCursor = (uploadCursor + 511UL) & ~511UL;

                    footprints[mip] = new PlacedSubresourceFootPrint
                    {
                        Offset = uploadCursor,
                        Footprint = new SubresourceFootPrint(format, (uint)mw, (uint)mh, 1, (uint)alignedRowPitch),
                    };
                    uploadCursor += alignedRowPitch * (ulong)mh;
                }

                var uploadBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(uploadCursor),
                    ResourceStates.GenericRead);
                uploadResources.Add(uploadBuf);

                var mapped = (byte*)uploadBuf.Map<byte>(0);
                try
                {
                    for (var mip = 0; mip < tex.Mips.Count; mip++)
                    {
                        var (data, mw, mh) = tex.Mips[mip];
                        var fp = footprints[mip];
                        var rowBytes = mw * 4;
                        var pitch = (int)fp.Footprint.RowPitch;
                        var dstBase = mapped + fp.Offset;
                        var src = data.AsSpan();
                        for (var y = 0; y < mh; y++)
                        {
                            src.Slice(y * rowBytes, rowBytes)
                                .CopyTo(new Span<byte>(dstBase + y * pitch, rowBytes));
                        }
                    }
                }
                finally
                {
                    uploadBuf.Unmap(0, null);
                }

                for (uint mip = 0; mip < tex.MipCount; mip++)
                {
                    var srcLoc = new TextureCopyLocation(uploadBuf, footprints[mip]);
                    var dstLoc = new TextureCopyLocation(texResource, mip);
                    uploadCmd.CopyTextureRegion(dstLoc, 0, 0, 0, srcLoc, null);
                }

                uploadCmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                    texResource,
                    ResourceStates.CopyDest,
                    ResourceStates.PixelShaderResource));

                var srv = bindless.AllocateSrv(texResource, new ShaderResourceViewDescription
                {
                    Format = format,
                    ViewDimension = ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MipLevels = tex.MipCount },
                });
                allocatedSrvs.Add(srv);
                texSrvIndices[ti] = srv.Index;
            }

            static uint MapSrv(uint decodedIndex, uint[] srvs) =>
                decodedIndex < (uint)srvs.Length ? srvs[decodedIndex] : InvalidBindless;

            var materialGpus = new PbrMaterialGpu[decoded.Materials.Count];
            for (var mi = 0; mi < decoded.Materials.Count; mi++)
            {
                var mat = decoded.Materials[mi];
                mat.BaseColorSrv = MapSrv(mat.BaseColorSrv, texSrvIndices);
                mat.MetallicRoughnessSrv = MapSrv(mat.MetallicRoughnessSrv, texSrvIndices);
                mat.NormalSrv = MapSrv(mat.NormalSrv, texSrvIndices);
                mat.EmissiveSrv = MapSrv(mat.EmissiveSrv, texSrvIndices);
                materialGpus[mi] = mat;
            }

            var verticesSpan = decoded.Vertices is List<PbrVertex> vList
                ? CollectionsMarshal.AsSpan(vList)
                : decoded.Vertices.ToArray().AsSpan();
            var indicesSpan = decoded.Indices is List<uint> iList
                ? CollectionsMarshal.AsSpan(iList)
                : decoded.Indices.ToArray().AsSpan();

            var (vertexBuf, vertexSrv) = CreateStructuredBuffer(
                device, uploadCmd, bindless, verticesSpan,
                resources, uploadResources, allocatedSrvs, $"Fensalir.GltfVB.{decoded.Name}");
            var (indexBuf, indexSrv) = CreateStructuredBuffer(
                device, uploadCmd, bindless, indicesSpan,
                resources, uploadResources, allocatedSrvs, $"Fensalir.GltfIB.{decoded.Name}");
            var (matBuf, matSrv) = CreateStructuredBuffer(
                device, uploadCmd, bindless, materialGpus.AsSpan(),
                resources, uploadResources, allocatedSrvs, $"Fensalir.GltfMat.{decoded.Name}");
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
                decoded.Name,
                vertexSrv,
                indexSrv,
                matSrv,
                decoded.SubMeshes,
                decoded.BoundsMin,
                decoded.BoundsMax,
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

    private static uint ComputeMipCount(uint width, uint height)
    {
        var maxDim = Math.Max(width, height);
        uint mips = 1;
        while (maxDim > 1)
        {
            maxDim >>= 1;
            mips++;
        }
        return mips;
    }

    private static List<(byte[] Data, int Width, int Height)> GenerateMipChain(
        byte[] level0,
        int width,
        int height,
        int mipCount,
        bool isSrgb,
        bool isNormalMap)
    {
        var chain = new List<(byte[], int, int)>(mipCount) { (level0, width, height) };
        var prev = level0;
        var pw = width;
        var ph = height;

        for (var mip = 1; mip < mipCount; mip++)
        {
            var nw = Math.Max(1, pw >> 1);
            var nh = Math.Max(1, ph >> 1);
            var next = new byte[nw * nh * 4];

            for (var y = 0; y < nh; y++)
            {
                var sy0 = Math.Min(y * 2, ph - 1);
                var sy1 = Math.Min(sy0 + 1, ph - 1);
                for (var x = 0; x < nw; x++)
                {
                    var sx0 = Math.Min(x * 2, pw - 1);
                    var sx1 = Math.Min(sx0 + 1, pw - 1);

                    var i00 = (sy0 * pw + sx0) * 4;
                    var i10 = (sy0 * pw + sx1) * 4;
                    var i01 = (sy1 * pw + sx0) * 4;
                    var i11 = (sy1 * pw + sx1) * 4;
                    var dst = (y * nw + x) * 4;

                    if (isSrgb)
                    {
                        var r = (SrgbToLinearLut[prev[i00]] + SrgbToLinearLut[prev[i10]] + SrgbToLinearLut[prev[i01]] + SrgbToLinearLut[prev[i11]]) * 0.25f;
                        var g = (SrgbToLinearLut[prev[i00 + 1]] + SrgbToLinearLut[prev[i10 + 1]] + SrgbToLinearLut[prev[i01 + 1]] + SrgbToLinearLut[prev[i11 + 1]]) * 0.25f;
                        var b = (SrgbToLinearLut[prev[i00 + 2]] + SrgbToLinearLut[prev[i10 + 2]] + SrgbToLinearLut[prev[i01 + 2]] + SrgbToLinearLut[prev[i11 + 2]]) * 0.25f;
                        var a = (prev[i00 + 3] + prev[i10 + 3] + prev[i01 + 3] + prev[i11 + 3] + 2) >> 2;

                        next[dst] = LinearToSrgbByte(r);
                        next[dst + 1] = LinearToSrgbByte(g);
                        next[dst + 2] = LinearToSrgbByte(b);
                        next[dst + 3] = (byte)a;
                    }
                    else if (isNormalMap)
                    {
                        var nx = (prev[i00] + prev[i10] + prev[i01] + prev[i11]) * (0.25f / 127.5f) - 1.0f;
                        var ny = (prev[i00 + 1] + prev[i10 + 1] + prev[i01 + 1] + prev[i11 + 1]) * (0.25f / 127.5f) - 1.0f;
                        var nz = (prev[i00 + 2] + prev[i10 + 2] + prev[i01 + 2] + prev[i11 + 2]) * (0.25f / 127.5f) - 1.0f;
                        var len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                        if (len > 1e-5f)
                        {
                            var inv = 1.0f / len;
                            nx *= inv;
                            ny *= inv;
                            nz *= inv;
                        }
                        else
                        {
                            nx = 0f; ny = 0f; nz = 1f;
                        }

                        next[dst] = (byte)Math.Clamp((int)MathF.Round((nx * 0.5f + 0.5f) * 255f), 0, 255);
                        next[dst + 1] = (byte)Math.Clamp((int)MathF.Round((ny * 0.5f + 0.5f) * 255f), 0, 255);
                        next[dst + 2] = (byte)Math.Clamp((int)MathF.Round((nz * 0.5f + 0.5f) * 255f), 0, 255);
                        next[dst + 3] = 255;
                    }
                    else
                    {
                        next[dst] = (byte)((prev[i00] + prev[i10] + prev[i01] + prev[i11] + 2) >> 2);
                        next[dst + 1] = (byte)((prev[i00 + 1] + prev[i10 + 1] + prev[i01 + 1] + prev[i11 + 1] + 2) >> 2);
                        next[dst + 2] = (byte)((prev[i00 + 2] + prev[i10 + 2] + prev[i01 + 2] + prev[i11 + 2] + 2) >> 2);
                        next[dst + 3] = (byte)((prev[i00 + 3] + prev[i10 + 3] + prev[i01 + 3] + prev[i11 + 3] + 2) >> 2);
                    }
                }
            }

            chain.Add((next, nw, nh));
            prev = next;
            pw = nw;
            ph = nh;
        }

        return chain;
    }

    private static void ComputeMaterialStats(
        in PbrMaterialGpu gpu,
        IReadOnlyList<DecodedGltfTexture> textures,
        out float roughnessMean,
        out float metallicHighFraction)
    {
        var rf = gpu.RoughnessFactor;
        var mf = gpu.EmissiveFactorAndMetallic.W;
        if (gpu.MetallicRoughnessSrv == InvalidBindless || gpu.MetallicRoughnessSrv >= (uint)textures.Count)
        {
            roughnessMean = rf;
            metallicHighFraction = mf > 0.5f ? 1.0f : 0.0f;
            return;
        }

        var mr = textures[(int)gpu.MetallicRoughnessSrv];
        var mip = mr.Mips[0];
        var w = mip.Width;
        var h = mip.Height;
        var data = mip.Data;
        var stepX = Math.Max(1, w / 64);
        var stepY = Math.Max(1, h / 64);

        double roughSum = 0.0;
        var metHigh = 0;
        var count = 0;
        for (var y = 0; y < h; y += stepY)
        {
            var rowOff = y * w * 4;
            for (var x = 0; x < w; x += stepX)
            {
                var off = rowOff + x * 4;
                var r = (data[off + 1] / 255.0f) * rf;
                var m = (data[off + 2] / 255.0f) * mf;
                roughSum += r;
                if (m > 0.5f)
                {
                    metHigh++;
                }
                count++;
            }
        }

        roughnessMean = count > 0 ? (float)(roughSum / count) : rf;
        metallicHighFraction = count > 0 ? (float)metHigh / count : (mf > 0.5f ? 1.0f : 0.0f);
    }

    private static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut();

    private static float[] BuildSrgbToLinearLut()
    {
        var lut = new float[256];
        for (var i = 0; i < 256; i++)
        {
            var c = i / 255.0f;
            lut[i] = c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }
        return lut;
    }

    private static byte LinearToSrgbByte(float linear)
    {
        var c = Math.Clamp(linear, 0f, 1f);
        var s = c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1.0f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(s * 255.0f), 0, 255);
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
