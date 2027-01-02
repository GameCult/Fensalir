using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fensalir.D3D12.Patina;

public enum PatinaFieldType
{
    Gray,
    Color,
    Vec2,
    Vec3,
    Id,
}

public enum PatinaNormalConvention
{
    OpenGl = 0,
    DirectX = 1,
}

public readonly record struct PatinaNodeRef(string NodeId, string Port = "out")
{
    public static PatinaNodeRef Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new PatinaIrException("Node reference cannot be empty.");
        }

        var dot = raw.IndexOf('.');
        if (dot < 0)
        {
            return new PatinaNodeRef(raw.Trim(), "out");
        }

        var nodeId = raw[..dot].Trim();
        var port = raw[(dot + 1)..].Trim();
        if (string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(port))
        {
            throw new PatinaIrException($"Invalid node reference '{raw}': expected '<nodeId>.<port>'.");
        }

        return new PatinaNodeRef(nodeId, port);
    }

    public override string ToString() => $"{NodeId}.{Port}";
}

public sealed record PatinaParamBinding(
    string Name,
    string TargetPath,
    float? Min = null,
    float? Max = null);

public sealed class PatinaIrException : InvalidOperationException
{
    public PatinaIrException(string message) : base(message) { }
    public PatinaIrException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed record PatinaIrNode(
    string Id,
    string Type,
    int Version,
    IReadOnlyDictionary<string, object?> Params,
    IReadOnlyDictionary<string, PatinaNodeRef> Inputs,
    int[]? Src = null);

public sealed record PatinaOwnNodeDef(
    string Name,
    IReadOnlyDictionary<string, string> Inputs,
    IReadOnlyDictionary<string, string> Outputs,
    string Wgsl,
    string WgslSha256);

public sealed record PatinaIrDocument(
    int PatinaIrVersion,
    string Kind,
    uint Seed,
    bool Wrap,
    string Tile,
    IReadOnlyList<PatinaIrNode> Nodes,
    IReadOnlyDictionary<string, PatinaNodeRef> Outputs,
    IReadOnlyDictionary<string, PatinaNodeRef> Names,
    IReadOnlyList<string>? AtlasFeeds = null,
    bool AtlasFill = true,
    IReadOnlyDictionary<string, PatinaOwnNodeDef>? Own = null);

public sealed record PatinaLayerInfo(
    string Name,
    int Index,
    string NodeId,
    string Mode,
    IReadOnlyList<string> Channels,
    PatinaNodeRef MaskRef,
    PatinaNodeRef AlphaRef,
    IReadOnlyDictionary<string, PatinaNodeRef> State,
    string BelowNodeId,
    bool Small,
    bool Off);

public sealed record PatinaMaterialInfo(
    string NodeId,
    float Relief,
    bool Wrap,
    float AoRadius,
    PatinaNodeRef RangeRef,
    float[]? FixedRange,
    bool Atlas,
    bool Fill,
    bool Detail,
    object? TileSize,
    string Tile);

public sealed record PatinaResolvedBinding(
    PatinaParamBinding Binding,
    string NodeId,
    string ParamName,
    string ParamType,
    string? LayerName);

public sealed class PatinaGraph
{
    private static readonly IReadOnlyDictionary<string, PatinaOwnNodeDef> EmptyOwnNodes =
        new Dictionary<string, PatinaOwnNodeDef>(StringComparer.Ordinal);

    public static readonly string[] CanonicalMaterialOutputs =
        ["albedo", "normal", "roughness", "metallic", "ao", "height"];

    internal PatinaGraph(
        PatinaIrDocument sourceDocument,
        PatinaIrDocument expandedDocument,
        PatinaNormalConvention normalConvention,
        IReadOnlyDictionary<PatinaNodeRef, PatinaFieldType> outputPortTypes,
        IReadOnlyDictionary<string, string> nodeKeys,
        PatinaMaterialInfo? material,
        IReadOnlyList<PatinaLayerInfo> layers,
        IReadOnlyDictionary<string, PatinaResolvedBinding> resolvedBindings)
    {
        SourceDocument = sourceDocument;
        ExpandedDocument = expandedDocument;
        NormalConvention = normalConvention;
        OutputPortTypes = outputPortTypes;
        NodeKeys = nodeKeys;
        Material = material;
        Layers = layers;
        ResolvedBindings = resolvedBindings;
    }

    public PatinaIrDocument SourceDocument { get; }
    public PatinaIrDocument ExpandedDocument { get; }
    public PatinaNormalConvention NormalConvention { get; }
    public IReadOnlyList<PatinaIrNode> Nodes => ExpandedDocument.Nodes;
    public IReadOnlyDictionary<string, PatinaNodeRef> Outputs => ExpandedDocument.Outputs;
    public IReadOnlyDictionary<string, PatinaNodeRef> Names => ExpandedDocument.Names;
    public IReadOnlyDictionary<string, PatinaOwnNodeDef> OwnNodes => ExpandedDocument.Own ?? EmptyOwnNodes;
    public IReadOnlyDictionary<PatinaNodeRef, PatinaFieldType> OutputPortTypes { get; }
    public IReadOnlyDictionary<string, string> NodeKeys { get; }
    public PatinaMaterialInfo? Material { get; }
    public IReadOnlyList<PatinaLayerInfo> Layers { get; }
    public IReadOnlyDictionary<string, PatinaResolvedBinding> ResolvedBindings { get; }

    public PatinaFieldType GetOutputType(PatinaNodeRef nodeRef)
    {
        if (OutputPortTypes.TryGetValue(nodeRef, out var fieldType))
        {
            return fieldType;
        }

        throw new PatinaIrException(
            $"Output reference '{nodeRef}' does not exist in expanded Patina graph.");
    }

    public static PatinaGraph LoadIrFile(
        string path,
        IReadOnlyList<PatinaParamBinding>? paramBindings = null,
        PatinaNormalConvention normalConvention = PatinaNormalConvention.OpenGl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var json = File.ReadAllText(path, Encoding.UTF8);
        return LoadIrJson(json, paramBindings, normalConvention);
    }

    public static PatinaGraph LoadIrJson(
        string json,
        IReadOnlyList<PatinaParamBinding>? paramBindings = null,
        PatinaNormalConvention normalConvention = PatinaNormalConvention.OpenGl)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new PatinaIrException("Patina IR JSON cannot be null or empty.");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
        }
        catch (JsonException ex)
        {
            throw new PatinaIrException($"Invalid Patina IR JSON: {ex.Message}", ex);
        }

        using (doc)
        {
            var sourceDoc = ParseAndValidateSourceDocument(doc.RootElement);
            var expanded = PatinaStackExpander.Expand(sourceDoc, normalConvention);
            var orderedNodes = ValidateAndTopologicalSort(expanded.Doc.Nodes, expanded.Doc.AtlasFeeds);
            var orderedDoc = expanded.Doc with { Nodes = orderedNodes };
            var outputTypes = ResolveAndValidateTypes(orderedDoc, expanded.ChannelTypes);
            var nodeKeys = ComputeNodeKeys(orderedDoc, resolution: 0);
            var resolvedBindings = ResolveBindings(sourceDoc, expanded, orderedDoc, paramBindings);

            return new PatinaGraph(
                sourceDoc,
                orderedDoc,
                normalConvention,
                outputTypes,
                nodeKeys,
                expanded.Material,
                expanded.Layers,
                resolvedBindings);
        }
    }

    internal static Dictionary<string, string> ComputeNodeKeys(PatinaIrDocument doc, int resolution)
    {
        var keys = new Dictionary<string, string>(doc.Nodes.Count, StringComparer.Ordinal);
        foreach (var node in doc.Nodes)
        {
            var inputKeys = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (portName, inputRef) in node.Inputs)
            {
                var srcKey = keys.TryGetValue(inputRef.NodeId, out var k)
                    ? k
                    : inputRef.NodeId;
                inputKeys[portName] = srcKey + "." + inputRef.Port;
            }

            keys[node.Id] = ComputeSingleNodeKey(node, inputKeys, doc.Seed, doc.Wrap, resolution, doc.Own);
        }

        return keys;
    }

    internal static string ComputeSingleNodeKey(
        PatinaIrNode node,
        IReadOnlyDictionary<string, string> inputKeys,
        uint seed,
        bool wrap,
        int resolution,
        IReadOnlyDictionary<string, PatinaOwnNodeDef>? own = null)
    {
        var payload = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["inputs"] = inputKeys,
            ["params"] = node.Params,
            ["resolution"] = resolution,
            ["seed"] = (long)seed,
            ["type"] = node.Type,
            ["version"] = node.Version,
            ["wrap"] = wrap,
        };
        if (own is not null && own.TryGetValue(node.Type, out var ownDef))
        {
            payload["own_wgsl_sha256"] = ownDef.WgslSha256;
        }

        var canonicalBytes = Encoding.UTF8.GetBytes(SerializeCanonical(payload));
        var hash = SHA256.HashData(canonicalBytes);
        return Convert.ToHexStringLower(hash);
    }

    internal static string SerializeCanonical(object? value)
    {
        var sb = new StringBuilder();
        AppendCanonical(value, sb);
        return sb.ToString();
    }

    private static void AppendCanonical(object? value, StringBuilder sb)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case int i:
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
                break;
            case long l:
                sb.Append(l.ToString(CultureInfo.InvariantCulture));
                break;
            case uint u:
                sb.Append(u.ToString(CultureInfo.InvariantCulture));
                break;
            case float f:
                if (!float.IsFinite(f))
                {
                    throw new PatinaIrException("NaN and Infinity have no canonical IR form.");
                }
                sb.Append((f == 0.0f ? 0.0f : f).ToString("R", CultureInfo.InvariantCulture));
                break;
            case double d:
                if (!double.IsFinite(d))
                {
                    throw new PatinaIrException("NaN and Infinity have no canonical IR form.");
                }
                var fd = (float)d;
                sb.Append((fd == 0.0f ? 0.0f : fd).ToString("R", CultureInfo.InvariantCulture));
                break;
            case string s:
                sb.Append(JsonSerializer.Serialize(s));
                break;
            case IReadOnlyDictionary<string, object?> dict:
                AppendCanonicalDict(dict.Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value)), sb);
                break;
            case IReadOnlyDictionary<string, string> strDict:
                AppendCanonicalDict(strDict.Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value)), sb);
                break;
            case System.Collections.IEnumerable seq:
                sb.Append('[');
                var first = true;
                foreach (var item in seq)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    AppendCanonical(item, sb);
                }
                sb.Append(']');
                break;
            default:
                throw new PatinaIrException($"Unsupported canonical IR value type '{value.GetType().Name}'.");
        }
    }

    private static void AppendCanonicalDict(IEnumerable<KeyValuePair<string, object?>> entries, StringBuilder sb)
    {
        sb.Append('{');
        var first = true;
        foreach (var kv in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(JsonSerializer.Serialize(kv.Key));
            sb.Append(':');
            AppendCanonical(kv.Value, sb);
        }
        sb.Append('}');
    }

    private static PatinaIrDocument ParseAndValidateSourceDocument(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new PatinaIrException("Patina IR root must be a JSON object.");
        }

        if (!root.TryGetProperty("patina_ir", out var verEl) ||
            verEl.ValueKind != JsonValueKind.Number ||
            !verEl.TryGetInt32(out var irVer) ||
            irVer != 1)
        {
            var got = root.TryGetProperty("patina_ir", out var rawVer) ? rawVer.ToString() : "<missing>";
            throw new PatinaIrException($"patina_ir must be 1, got {got}.");
        }

        if (!root.TryGetProperty("kind", out var kindEl) ||
            kindEl.ValueKind != JsonValueKind.String ||
            kindEl.GetString() is not ("material" or "asset"))
        {
            throw new PatinaIrException("Patina IR 'kind' must be 'material' or 'asset'.");
        }
        var kind = kindEl.GetString()!;

        if (!root.TryGetProperty("seed", out var seedEl) ||
            seedEl.ValueKind != JsonValueKind.Number ||
            !seedEl.TryGetInt64(out var seedLong) ||
            seedLong < 0 ||
            seedLong > uint.MaxValue)
        {
            throw new PatinaIrException("Patina IR 'seed' must be an integer in [0, 4294967295].");
        }
        var seed = (uint)seedLong;

        if (!root.TryGetProperty("wrap", out var wrapEl) ||
            wrapEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new PatinaIrException("Patina IR 'wrap' must be true or false.");
        }
        var wrap = wrapEl.GetBoolean();

        var tile = "xy";
        if (root.TryGetProperty("tile", out var tileEl))
        {
            if (tileEl.ValueKind != JsonValueKind.String ||
                tileEl.GetString() is not ("xy" or "x" or "none"))
            {
                throw new PatinaIrException("Patina IR 'tile' must be 'xy', 'x', or 'none'.");
            }
            tile = tileEl.GetString()!;
        }

        List<string>? atlasFeeds = null;
        if (root.TryGetProperty("atlas_feeds", out var feedsEl) && feedsEl.ValueKind == JsonValueKind.Array)
        {
            atlasFeeds = [];
            foreach (var item in feedsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } fs)
                {
                    atlasFeeds.Add(fs);
                }
            }
        }

        var atlasFill = true;
        if (root.TryGetProperty("atlas_fill", out var fillEl) &&
            fillEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            atlasFill = fillEl.GetBoolean();
        }

        var ownNodes = ParseOwnDefinitions(root);

        if (!root.TryGetProperty("nodes", out var nodesEl) || nodesEl.ValueKind != JsonValueKind.Array)
        {
            throw new PatinaIrException("Patina IR 'nodes' must be an array.");
        }

        var nodes = new List<PatinaIrNode>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var defaultOutputsByBundle = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var nodeEl in nodesEl.EnumerateArray())
        {
            if (nodeEl.ValueKind != JsonValueKind.Object)
            {
                throw new PatinaIrException($"Patina IR nodes[{nodes.Count}] must be a JSON object.");
            }

            if (!nodeEl.TryGetProperty("id", out var idEl) ||
                idEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(idEl.GetString()))
            {
                throw new PatinaIrException($"Patina IR nodes[{nodes.Count}] must have a non-empty string 'id'.");
            }
            var id = idEl.GetString()!;
            if (id.Contains(':') || id.Contains('.'))
            {
                throw new PatinaIrException(
                    $"Node id '{id}' cannot contain ':' or '.' (reserved for stack expander synthetic nodes and port separators).");
            }
            if (id.Length != id.Trim().Length)
            {
                throw new PatinaIrException(
                    $"Node id '{id}' cannot have leading or trailing whitespace.");
            }
            if (!seenIds.Add(id))
            {
                throw new PatinaIrException($"Duplicate node id '{id}' in Patina IR.");
            }

            if (!nodeEl.TryGetProperty("type", out var typeEl) ||
                typeEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(typeEl.GetString()))
            {
                throw new PatinaIrException($"Node '{id}': missing or invalid string 'type'.");
            }
            var type = typeEl.GetString()!;

            if (!PatinaNodeCatalog.IsKnownType(type, ownNodes))
            {
                throw new PatinaIrException(
                    $"Node '{id}' has unknown/unsupported type '{type}'.");
            }

            if (!nodeEl.TryGetProperty("version", out var nodeVerEl) ||
                nodeVerEl.ValueKind != JsonValueKind.Number ||
                !nodeVerEl.TryGetInt32(out var version))
            {
                throw new PatinaIrException($"Node '{id}' (type '{type}'): 'version' must be an integer.");
            }

            // Note: <= decl.Version is accepted for backwards schema compatibility; strict == decl.Version is a minor schema fork.
            var maxVersion = PatinaNodeCatalog.IsBundle(type)
                ? 1
                : PatinaNodeCatalog.GetDecl(type, ownNodes).Version;
            if (version <= 0 || version > maxVersion)
            {
                throw new PatinaIrException(
                    $"Node '{id}' (type '{type}'): unsupported version {version} (expected 1..{maxVersion}).");
            }

            var paramDict = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (nodeEl.TryGetProperty("params", out var paramsEl))
            {
                if (paramsEl.ValueKind != JsonValueKind.Object)
                {
                    throw new PatinaIrException($"Node '{id}' (type '{type}'): 'params' must be an object.");
                }
                foreach (var prop in paramsEl.EnumerateObject())
                {
                    paramDict[prop.Name] = ConvertJsonValue(prop.Value, id, type, prop.Name);
                }
            }

            ValidateNodeParams(id, type, paramDict, ownNodes);

            var inputsDict = new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal);
            if (nodeEl.TryGetProperty("inputs", out var inputsEl))
            {
                if (inputsEl.ValueKind != JsonValueKind.Object)
                {
                    throw new PatinaIrException($"Node '{id}' (type '{type}'): 'inputs' must be an object.");
                }
                foreach (var prop in inputsEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        throw new PatinaIrException(
                            $"Node '{id}' (type '{type}'): input '{prop.Name}' must be a string reference.");
                    }
                    var rawRef = prop.Value.GetString()!;
                    inputsDict[prop.Name] = PatinaNodeRef.Parse(rawRef);
                }
            }

            int[]? src = null;
            if (nodeEl.TryGetProperty("src", out var srcEl) && srcEl.ValueKind == JsonValueKind.Array)
            {
                var items = srcEl.EnumerateArray().ToArray();
                if (items.Length == 4 && items.All(x => x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out _)))
                {
                    src = items.Select(x => x.GetInt32()).ToArray();
                }
            }

            if (PatinaNodeCatalog.IsBundle(type))
            {
                defaultOutputsByBundle[id] = PatinaNodeCatalog.GetDefaultOutput(type, ownNodes);
            }

            nodes.Add(new PatinaIrNode(id, type, version, paramDict, inputsDict, src));
        }

        // Validate and topologically sort source graph before expansion so cycles and ordering errors fail cleanly.
        var orderedNodes = ValidateAndTopologicalSort(nodes, atlasFeeds);

        var outputs = ParseRefTable(root, "outputs", seenIds, defaultOutputsByBundle, requireExplicitPort: true);
        var names = ParseRefTable(root, "names", seenIds, defaultOutputsByBundle, requireExplicitPort: false);

        return new PatinaIrDocument(irVer, kind, seed, wrap, tile, orderedNodes, outputs, names, atlasFeeds, atlasFill, ownNodes);
    }

    private static IReadOnlyDictionary<string, PatinaOwnNodeDef>? ParseOwnDefinitions(JsonElement root)
    {
        if (!root.TryGetProperty("own", out var ownEl))
        {
            return null;
        }
        if (ownEl.ValueKind != JsonValueKind.Object)
        {
            throw new PatinaIrException("Patina IR 'own' must be a JSON object.");
        }

        var defs = new Dictionary<string, PatinaOwnNodeDef>(StringComparer.Ordinal);
        foreach (var prop in ownEl.EnumerateObject())
        {
            var name = prop.Name;
            if (!name.StartsWith("own_", StringComparison.Ordinal))
            {
                throw new PatinaIrException($"Patina IR 'own' entry '{name}' must start with 'own_'.");
            }
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                throw new PatinaIrException($"Patina IR 'own[\"{name}\"]' must be a JSON object.");
            }
            if (!prop.Value.TryGetProperty("wgsl", out var wgslEl) ||
                wgslEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(wgslEl.GetString()))
            {
                throw new PatinaIrException($"Patina IR 'own[\"{name}\"]' must have a non-empty string 'wgsl'.");
            }
            var wgsl = wgslEl.GetString()!;

            var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
            if (prop.Value.TryGetProperty("inputs", out var inputsEl))
            {
                if (inputsEl.ValueKind != JsonValueKind.Object)
                {
                    throw new PatinaIrException($"Patina IR 'own[\"{name}\"].inputs' must be a JSON object.");
                }
                foreach (var inProp in inputsEl.EnumerateObject())
                {
                    if (inProp.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(inProp.Value.GetString()))
                    {
                        throw new PatinaIrException($"Patina IR 'own[\"{name}\"].inputs[\"{inProp.Name}\"]' must be a field kind string.");
                    }
                    inputs[inProp.Name] = inProp.Value.GetString()!;
                }
            }

            if (!prop.Value.TryGetProperty("outputs", out var outputsEl) || outputsEl.ValueKind != JsonValueKind.Object)
            {
                throw new PatinaIrException($"Patina IR 'own[\"{name}\"].outputs' must be a JSON object.");
            }
            var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var outProp in outputsEl.EnumerateObject())
            {
                if (outProp.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(outProp.Value.GetString()))
                {
                    throw new PatinaIrException($"Patina IR 'own[\"{name}\"].outputs[\"{outProp.Name}\"]' must be a field kind string.");
                }
                outputs[outProp.Name] = outProp.Value.GetString()!;
            }
            if (outputs.Count == 0)
            {
                throw new PatinaIrException($"Patina IR 'own[\"{name}\"].outputs' must declare at least one output.");
            }

            var sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(wgsl)));
            defs[name] = new PatinaOwnNodeDef(name, inputs, outputs, wgsl, sha256);
        }

        return defs;
    }

    private static Dictionary<string, PatinaNodeRef> ParseRefTable(
        JsonElement root,
        string propertyName,
        HashSet<string> seenIds,
        Dictionary<string, string> defaultBundleOutputs,
        bool requireExplicitPort)
    {
        var table = new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal);
        if (!root.TryGetProperty(propertyName, out var el))
        {
            return table;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            throw new PatinaIrException($"Patina IR '{propertyName}' must be a JSON object.");
        }

        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String)
            {
                throw new PatinaIrException($"Patina IR '{propertyName}[\"{prop.Name}\"]' must be a string.");
            }
            var raw = prop.Value.GetString()!;
            if (requireExplicitPort && !raw.Contains('.'))
            {
                throw new PatinaIrException($"Patina IR 'outputs[\"{prop.Name}\"]' must specify '<id>.<port>', got '{raw}'.");
            }
            var parsed = PatinaNodeRef.Parse(raw);
            if (!raw.Contains('.') && defaultBundleOutputs.TryGetValue(parsed.NodeId, out var defOut))
            {
                parsed = new PatinaNodeRef(parsed.NodeId, defOut);
            }
            if (!seenIds.Contains(parsed.NodeId))
            {
                throw new PatinaIrException(
                    $"Patina IR '{propertyName}[\"{prop.Name}\"]' refers to unknown node '{parsed.NodeId}'.");
            }
            table[prop.Name] = parsed;
        }

        return table;
    }

    private static object? ConvertJsonValue(JsonElement el, string nodeId, string nodeType, string paramPath)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
            {
                if (el.TryGetInt64(out var l))
                {
                    return l;
                }
                if (!el.TryGetDouble(out var d) || !double.IsFinite(d))
                {
                    throw new PatinaIrException(
                        $"Node '{nodeId}' (type '{nodeType}'): parameter '{paramPath}' has non-finite (NaN/Infinity) numeric value.");
                }
                return d;
            }
            case JsonValueKind.String:
            {
                var s = el.GetString()!;
                if (string.Equals(s, "NaN", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s, "Infinity", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s, "-Infinity", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s, "+Infinity", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s, "Inf", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s, "-Inf", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PatinaIrException(
                        $"Node '{nodeId}' (type '{nodeType}'): parameter '{paramPath}' has non-finite value '{s}'.");
                }
                return s;
            }
            case JsonValueKind.Array:
            {
                var list = new List<object?>();
                var idx = 0;
                foreach (var item in el.EnumerateArray())
                {
                    list.Add(ConvertJsonValue(item, nodeId, nodeType, $"{paramPath}[{idx}]"));
                    idx++;
                }
                return list;
            }
            case JsonValueKind.Object:
            {
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var prop in el.EnumerateObject())
                {
                    dict[prop.Name] = ConvertJsonValue(prop.Value, nodeId, nodeType, $"{paramPath}.{prop.Name}");
                }
                return dict;
            }
            default:
                throw new PatinaIrException(
                    $"Node '{nodeId}' (type '{nodeType}'): unsupported JSON value kind {el.ValueKind} for parameter '{paramPath}'.");
        }
    }

    private static void ValidateNodeParams(
        string nodeId,
        string nodeType,
        IReadOnlyDictionary<string, object?> paramDict,
        IReadOnlyDictionary<string, PatinaOwnNodeDef>? own = null)
    {
        if (PatinaNodeCatalog.IsBundle(nodeType))
        {
            return;
        }

        var decl = PatinaNodeCatalog.GetDecl(nodeType, own);
        foreach (var pDecl in decl.Params)
        {
            if (pDecl.IsRequired && (!paramDict.TryGetValue(pDecl.Name, out var reqVal) || reqVal is null))
            {
                throw new PatinaIrException(
                    $"Node '{nodeId}' (type '{nodeType}'): missing required parameter '{pDecl.Name}'.");
            }
        }
        foreach (var (paramName, val) in paramDict)
        {
            if (!decl.ParamsByName.TryGetValue(paramName, out var pDecl))
            {
                continue;
            }

            switch (pDecl.Kind)
            {
                case "Float":
                case "Length":
                {
                    var d = AsFiniteDouble(val, nodeId, nodeType, paramName);
                    if ((pDecl.Min.HasValue && d < pDecl.Min.Value) ||
                        (pDecl.Max.HasValue && d > pDecl.Max.Value))
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): parameter '{paramName}' value {d} is outside [{pDecl.Min}, {pDecl.Max}].");
                    }
                    break;
                }
                case "Int":
                case "Seed":
                {
                    var l = AsWholeLong(val, nodeId, nodeType, paramName);
                    if ((pDecl.Min.HasValue && l < pDecl.Min.Value) ||
                        (pDecl.Max.HasValue && l > pDecl.Max.Value))
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): parameter '{paramName}' value {l} is outside [{pDecl.Min}, {pDecl.Max}].");
                    }
                    break;
                }
                case "Bool":
                {
                    if (val is not bool && val is not long and not int)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): parameter '{paramName}' must be a boolean.");
                    }
                    break;
                }
                case "Enum":
                {
                    if (val is not string es)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): parameter '{paramName}' must be a string enum choice, got '{val ?? "null"}'.");
                    }
                    if (pDecl.Choices is not null && !pDecl.Choices.Contains(es, StringComparer.Ordinal))
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): parameter '{paramName}' value '{es}' is not one of [{string.Join(", ", pDecl.Choices)}].");
                    }
                    break;
                }
                case "ColorParam":
                {
                    if (val is not IReadOnlyList<object?> arr || arr.Count != 3)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): ColorParam '{paramName}' must be a 3-element array.");
                    }
                    for (var i = 0; i < 3; i++)
                    {
                        _ = AsFiniteFloat(arr[i], nodeId, nodeType, $"{paramName}[{i}]");
                    }
                    break;
                }
                case "IntVec2Param":
                {
                    const long MaxIntVec2Abs = 4096;
                    if (val is not IReadOnlyList<object?> arr || arr.Count != 2)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): IntVec2Param '{paramName}' must be a 2-element integer array.");
                    }
                    for (var i = 0; i < 2; i++)
                    {
                        var l = AsWholeLong(arr[i], nodeId, nodeType, $"{paramName}[{i}]");
                        if (l < -MaxIntVec2Abs || l > MaxIntVec2Abs)
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): IntVec2Param '{paramName}[{i}]' value {l} is outside [-{MaxIntVec2Abs}, {MaxIntVec2Abs}].");
                        }
                        if ((pDecl.Min.HasValue && l < pDecl.Min.Value) ||
                            (pDecl.Max.HasValue && l > pDecl.Max.Value))
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): IntVec2Param '{paramName}[{i}]' value {l} is outside [{pDecl.Min}, {pDecl.Max}].");
                        }
                        if ((nodeType is "aniso_noise" or "planks" or "bricks" or "masonry" or "cast_concrete") &&
                            (paramName is "scale" or "count" or "repeat") &&
                            l < 1)
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): divisor '{paramName}[{i}]' must be >= 1, got {l}.");
                        }
                    }
                    break;
                }
                case "Vec2Param":
                {
                    if (val is not IReadOnlyList<object?> arr || arr.Count != 2)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): Vec2Param '{paramName}' must be a 2-element numeric array.");
                    }
                    for (var i = 0; i < 2; i++)
                    {
                        var d = AsFiniteDouble(arr[i], nodeId, nodeType, $"{paramName}[{i}]");
                        _ = AsFiniteFloat(arr[i], nodeId, nodeType, $"{paramName}[{i}]");
                        if ((pDecl.Min.HasValue && d < pDecl.Min.Value) ||
                            (pDecl.Max.HasValue && d > pDecl.Max.Value))
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): Vec2Param '{paramName}[{i}]' value {d} is outside [{pDecl.Min}, {pDecl.Max}].");
                        }
                    }
                    break;
                }
                case "Vec3Param":
                {
                    if (val is not IReadOnlyList<object?> arr || arr.Count != 3)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): Vec3Param '{paramName}' must be a 3-element numeric array.");
                    }
                    for (var i = 0; i < 3; i++)
                    {
                        var d = AsFiniteDouble(arr[i], nodeId, nodeType, $"{paramName}[{i}]");
                        _ = AsFiniteFloat(arr[i], nodeId, nodeType, $"{paramName}[{i}]");
                        if ((pDecl.Min.HasValue && d < pDecl.Min.Value) ||
                            (pDecl.Max.HasValue && d > pDecl.Max.Value))
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): Vec3Param '{paramName}[{i}]' value {d} is outside [{pDecl.Min}, {pDecl.Max}].");
                        }
                    }
                    break;
                }
                case "Positions":
                {
                    const int MaxPositions = 4096;
                    if (val is not IReadOnlyList<object?> positions)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): Positions '{paramName}' must be an array of [x, y] pairs.");
                    }
                    if (positions.Count > MaxPositions)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): Positions '{paramName}' has {positions.Count} entries (max {MaxPositions}).");
                    }
                    for (var i = 0; i < positions.Count; i++)
                    {
                        if (positions[i] is not IReadOnlyList<object?> pair || pair.Count != 2)
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): Positions '{paramName}[{i}]' must be a 2-element [x, y] pair.");
                        }
                        _ = AsFiniteFloat(pair[0], nodeId, nodeType, $"{paramName}[{i}][0]");
                        _ = AsFiniteFloat(pair[1], nodeId, nodeType, $"{paramName}[{i}][1]");
                    }
                    break;
                }
                case "Numbers":
                {
                    const int MaxNumbers = 4096;
                    if (val is not IReadOnlyList<object?> arr)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): Numbers '{paramName}' must be a numeric array.");
                    }
                    if (arr.Count > MaxNumbers)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): Numbers '{paramName}' has {arr.Count} entries (max {MaxNumbers}).");
                    }
                    var nums = new float[arr.Count];
                    for (var i = 0; i < arr.Count; i++)
                    {
                        nums[i] = AsFiniteFloat(arr[i], nodeId, nodeType, $"{paramName}[{i}]");
                    }
                    if (nodeType is PatinaMaterialEvaluator.OwnClayTilesType or PatinaMaterialEvaluator.OwnSlateLauzesType)
                    {
                        if (nums.Length != 4)
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): 'numbers' must be a float array of length 4.");
                        }
                        if (nums[0] <= 0.0f || nums[2] <= 0.0f || nums[3] <= 0.0f)
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): 'numbers' divisors [0] (units={nums[0]}), [2] (nx={nums[2]}), [3] (ny={nums[3]}) must be > 0.");
                        }
                    }
                    break;
                }
                case "ColorStops":
                {
                    if (val is not IReadOnlyList<object?> stops || stops.Count == 0 || stops.Count > 16)
                    {
                        throw new PatinaIrException(
                            $"Node '{nodeId}' (type '{nodeType}'): ColorStops '{paramName}' must be an array of 1..16 stops.");
                    }
                    for (var i = 0; i < stops.Count; i++)
                    {
                        if (stops[i] is not IReadOnlyList<object?> stop)
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): ColorStops '{paramName}[{i}]' must be an array.");
                        }
                        double pos;
                        if (stop.Count == 4)
                        {
                            pos = AsFiniteFloat(stop[0], nodeId, nodeType, $"{paramName}[{i}][0]");
                            _ = AsFiniteFloat(stop[1], nodeId, nodeType, $"{paramName}[{i}][1]");
                            _ = AsFiniteFloat(stop[2], nodeId, nodeType, $"{paramName}[{i}][2]");
                            _ = AsFiniteFloat(stop[3], nodeId, nodeType, $"{paramName}[{i}][3]");
                        }
                        else if (stop.Count == 2 && stop[1] is IReadOnlyList<object?> rgb && rgb.Count == 3)
                        {
                            pos = AsFiniteFloat(stop[0], nodeId, nodeType, $"{paramName}[{i}][0]");
                            _ = AsFiniteFloat(rgb[0], nodeId, nodeType, $"{paramName}[{i}][1][0]");
                            _ = AsFiniteFloat(rgb[1], nodeId, nodeType, $"{paramName}[{i}][1][1]");
                            _ = AsFiniteFloat(rgb[2], nodeId, nodeType, $"{paramName}[{i}][1][2]");
                        }
                        else
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): ColorStops '{paramName}[{i}]' must be [pos, r, g, b] or [pos, [r, g, b]].");
                        }
                        if ((pDecl.Min.HasValue && pos < pDecl.Min.Value) ||
                            (pDecl.Max.HasValue && pos > pDecl.Max.Value))
                        {
                            throw new PatinaIrException(
                                $"Node '{nodeId}' (type '{nodeType}'): ColorStops '{paramName}[{i}].pos' value {pos} is outside [{pDecl.Min}, {pDecl.Max}].");
                        }
                    }
                    break;
                }
            }
        }
    }

    internal static float AsFiniteFloat(object? val, string nodeId, string nodeType, string paramName)
    {
        var d = AsFiniteDouble(val, nodeId, nodeType, paramName);
        var f = (float)d;
        if (!float.IsFinite(f))
        {
            throw new PatinaIrException(
                $"Node '{nodeId}' (type '{nodeType}'): parameter '{paramName}' value {d} overflows finite float32.");
        }
        return f;
    }

    internal static double AsFiniteDouble(object? val, string nodeId, string nodeType, string paramName)
    {
        switch (val)
        {
            case double d when double.IsFinite(d):
                return d;
            case float f when float.IsFinite(f):
                return f;
            case long l:
                return l;
            case int i:
                return i;
            default:
                throw new PatinaIrException(
                    $"Node '{nodeId}' (type '{nodeType}'): parameter '{paramName}' must be a finite number, got '{val ?? "null"}'.");
        }
    }

    private static long AsWholeLong(object? val, string nodeId, string nodeType, string paramName)
    {
        switch (val)
        {
            case long l:
                return l;
            case int i:
                return i;
            case double d when double.IsFinite(d) && Math.Truncate(d) == d && d >= long.MinValue && d <= long.MaxValue:
                return (long)d;
            default:
                throw new PatinaIrException(
                    $"Node '{nodeId}' (type '{nodeType}'): parameter '{paramName}' must be an integer, got '{val ?? "null"}'.");
        }
    }

    private static IReadOnlyList<PatinaIrNode> ValidateAndTopologicalSort(
        IReadOnlyList<PatinaIrNode> nodes,
        IReadOnlyList<string>? atlasFeeds)
    {
        var byId = new Dictionary<string, PatinaIrNode>(nodes.Count, StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            byId[node.Id] = node;
        }

        var meshFeeds = new HashSet<string>(atlasFeeds ?? [], StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            foreach (var (port, inputRef) in node.Inputs)
            {
                if (inputRef.NodeId.StartsWith("mesh:", StringComparison.Ordinal) &&
                    meshFeeds.Contains(inputRef.NodeId))
                {
                    continue;
                }
                if (!byId.ContainsKey(inputRef.NodeId))
                {
                    throw new PatinaIrException(
                        $"Node '{node.Id}' (type '{node.Type}'): input '{port}' references missing node '{inputRef.NodeId}'.");
                }
            }
        }

        // Iterative explicit-stack 3-color DFS (0=white, 1=gray, 2=black) avoids StackOverflowException on deep chains.
        var color = new Dictionary<string, int>(nodes.Count, StringComparer.Ordinal);
        var ordered = new List<PatinaIrNode>(nodes.Count);
        var stack = new Stack<(PatinaIrNode Node, bool Entering)>();
        var depScratch = new List<PatinaIrNode>();

        foreach (var root in nodes)
        {
            if (color.GetValueOrDefault(root.Id, 0) != 0)
            {
                continue;
            }

            stack.Push((root, true));
            while (stack.Count > 0)
            {
                var (node, entering) = stack.Pop();
                if (!entering)
                {
                    if (color.GetValueOrDefault(node.Id, 0) != 2)
                    {
                        color[node.Id] = 2;
                        ordered.Add(node);
                    }
                    continue;
                }

                var state = color.GetValueOrDefault(node.Id, 0);
                if (state == 2)
                {
                    continue;
                }
                if (state == 1)
                {
                    throw new PatinaIrException(
                        $"Cyclic graph detected at node '{node.Id}' (type '{node.Type}').");
                }

                color[node.Id] = 1;
                stack.Push((node, false));

                depScratch.Clear();
                foreach (var (_, inputRef) in node.Inputs)
                {
                    if (!byId.TryGetValue(inputRef.NodeId, out var dep))
                    {
                        continue;
                    }
                    var depState = color.GetValueOrDefault(dep.Id, 0);
                    if (depState == 1)
                    {
                        throw new PatinaIrException(
                            $"Cyclic graph detected: node '{node.Id}' (type '{node.Type}') depends cyclically on node '{dep.Id}' (type '{dep.Type}').");
                    }
                    if (depState == 0)
                    {
                        depScratch.Add(dep);
                    }
                }

                for (var i = depScratch.Count - 1; i >= 0; i--)
                {
                    stack.Push((depScratch[i], true));
                }
            }
        }

        return ordered;
    }

    private static Dictionary<PatinaNodeRef, PatinaFieldType> ResolveAndValidateTypes(
        PatinaIrDocument doc,
        IReadOnlyList<PatinaSurfaceChannelCheck> surfaceChecks)
    {
        var portTypes = new Dictionary<PatinaNodeRef, PatinaFieldType>();
        if (doc.AtlasFeeds is not null)
        {
            foreach (var feed in doc.AtlasFeeds)
            {
                if (!feed.StartsWith("mesh:", StringComparison.Ordinal))
                {
                    continue;
                }

                var feedType = feed switch
                {
                    "mesh:frame_t" or "mesh:frame_b" or "mesh:normal_ws" or "mesh:normal_os"
                        or "mesh:position_os" or "mesh:position_ws" or "mesh:position" or "mesh:normal" => PatinaFieldType.Vec3,
                    "mesh:uv" => PatinaFieldType.Vec2,
                    "mesh:coverage" or "mesh:ao" or "mesh:curvature" or "mesh:thickness"
                        or "mesh:height" or "mesh:mask" => PatinaFieldType.Gray,
                    "mesh:island_id" or "mesh:id" => PatinaFieldType.Id,
                    _ => throw new PatinaIrException($"Unknown atlas_feeds entry '{feed}'."),
                };
                portTypes[new PatinaNodeRef(feed, "out")] = feedType;
            }
        }

        foreach (var node in doc.Nodes)
        {
            ValidateNodeParams(node.Id, node.Type, node.Params, doc.Own);
            var decl = PatinaNodeCatalog.GetDecl(node.Type, doc.Own);
            var resolvedInputs = new Dictionary<string, PatinaFieldType>(StringComparer.Ordinal);

            foreach (var reqInput in decl.RequiredInputs)
            {
                if (!node.Inputs.ContainsKey(reqInput.Key))
                {
                    throw new PatinaIrException(
                        $"Node '{node.Id}' (type '{node.Type}'): missing required input '{reqInput.Key}'.");
                }
            }

            foreach (var (inPort, inRef) in node.Inputs)
            {
                if (!decl.AllInputs.TryGetValue(inPort, out var expectedConstraint))
                {
                    throw new PatinaIrException(
                        $"Node '{node.Id}' (type '{node.Type}'): unknown input port '{inPort}'.");
                }

                if (!portTypes.TryGetValue(inRef, out var actualType))
                {
                    throw new PatinaIrException(
                        $"Node '{node.Id}' (type '{node.Type}'): input '{inPort}' refers to unknown output '{inRef}'.");
                }

                if (!PatinaNodeCatalog.AcceptsType(expectedConstraint, actualType))
                {
                    throw new PatinaIrException(
                        $"Node '{node.Id}' (type '{node.Type}'): input '{inPort}' expects {expectedConstraint}, got {actualType} from '{inRef}'.");
                }

                resolvedInputs[inPort] = actualType;
            }

            foreach (var (outPort, outSpec) in decl.Outputs)
            {
                var concrete = PatinaNodeCatalog.ResolveOutputType(outSpec, resolvedInputs, node.Id, node.Type);
                portTypes[new PatinaNodeRef(node.Id, outPort)] = concrete;
            }
        }

        foreach (var check in surfaceChecks)
        {
            if (!portTypes.TryGetValue(check.Ref, out var actual))
            {
                throw new PatinaIrException(
                    $"Node '{check.SurfaceId}' (type 'surface'): channel '{check.Channel}' refers to unknown output '{check.Ref}'.");
            }
            if (actual != check.ExpectedType)
            {
                throw new PatinaIrException(
                    $"Node '{check.SurfaceId}' (type 'surface'): channel '{check.Channel}' requires {check.ExpectedType}, got {actual} from '{check.Ref}'.");
            }
        }

        foreach (var (outName, outRef) in doc.Outputs)
        {
            if (!portTypes.TryGetValue(outRef, out var actual))
            {
                throw new PatinaIrException(
                    $"Patina IR output '{outName}' refers to unknown output '{outRef}'.");
            }

            switch (outName)
            {
                case "albedo":
                case "emissive":
                    if (actual != PatinaFieldType.Color)
                    {
                        throw new PatinaIrException(
                            $"Patina IR output '{outName}' requires Color, got {actual} from '{outRef}'.");
                    }
                    break;
                case "normal":
                    if (actual is not (PatinaFieldType.Vec3 or PatinaFieldType.Color))
                    {
                        throw new PatinaIrException(
                            $"Patina IR output '{outName}' requires Vec3 or Color, got {actual} from '{outRef}'.");
                    }
                    break;
                case "roughness":
                case "metallic":
                case "ao":
                case "height":
                case "opacity":
                    if (actual != PatinaFieldType.Gray)
                    {
                        throw new PatinaIrException(
                            $"Patina IR output '{outName}' requires Gray, got {actual} from '{outRef}'.");
                    }
                    break;
                default:
                    if (doc.Kind == "material" && actual == PatinaFieldType.Id)
                    {
                        throw new PatinaIrException(
                            $"Patina IR material output '{outName}' cannot bind {actual} (R32_UInt) from '{outRef}' into a float4 material output.");
                    }
                    break;
            }
        }

        return portTypes;
    }

    private static Dictionary<string, PatinaResolvedBinding> ResolveBindings(
        PatinaIrDocument sourceDoc,
        PatinaStackExpanded expanded,
        PatinaIrDocument expandedDoc,
        IReadOnlyList<PatinaParamBinding>? bindings)
    {
        var result = new Dictionary<string, PatinaResolvedBinding>(StringComparer.Ordinal);
        if (bindings is null || bindings.Count == 0)
        {
            return result;
        }

        var sourceById = sourceDoc.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var expandedById = expandedDoc.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var layersByName = expanded.Layers.ToDictionary(l => l.Name, StringComparer.Ordinal);
        var availableLayers = expanded.Layers.Count > 0 ? string.Join(", ", expanded.Layers.Select(l => l.Name)) : "<none>";
        var availableNames = sourceDoc.Names.Count > 0 ? string.Join(", ", sourceDoc.Names.Keys.OrderBy(k => k, StringComparer.Ordinal)) : "<none>";

        foreach (var binding in bindings)
        {
            if (string.IsNullOrWhiteSpace(binding.Name))
            {
                throw new PatinaIrException("PatinaParamBinding.Name cannot be empty.");
            }
            if (result.ContainsKey(binding.Name))
            {
                throw new PatinaIrException($"Duplicate PatinaParamBinding name '{binding.Name}'.");
            }
            if (binding.Min.HasValue && !float.IsFinite(binding.Min.Value))
            {
                throw new PatinaIrException($"PatinaParamBinding '{binding.Name}': Min must be finite.");
            }
            if (binding.Max.HasValue && !float.IsFinite(binding.Max.Value))
            {
                throw new PatinaIrException($"PatinaParamBinding '{binding.Name}': Max must be finite.");
            }
            if (binding.Min.HasValue && binding.Max.HasValue && binding.Min.Value > binding.Max.Value)
            {
                throw new PatinaIrException($"PatinaParamBinding '{binding.Name}': Min ({binding.Min}) cannot exceed Max ({binding.Max}).");
            }
            if (string.IsNullOrWhiteSpace(binding.TargetPath))
            {
                throw new PatinaIrException($"PatinaParamBinding '{binding.Name}': TargetPath cannot be empty.");
            }

            string targetNodeId;
            string paramName;
            string? layerName = null;

            if (binding.TargetPath.StartsWith("layer:", StringComparison.Ordinal))
            {
                var rest = binding.TargetPath["layer:".Length..];
                var dot = rest.LastIndexOf('.');
                if (dot <= 0 || dot == rest.Length - 1)
                {
                    throw new PatinaIrException(
                        $"PatinaParamBinding '{binding.Name}': invalid layer TargetPath '{binding.TargetPath}'. Expected 'layer:<layerName>.<param>'.");
                }

                var candidateLayer = rest[..dot];
                var rawParam = rest[(dot + 1)..];
                if (candidateLayer.EndsWith(".height", StringComparison.Ordinal) &&
                    !layersByName.ContainsKey(candidateLayer))
                {
                    candidateLayer = candidateLayer[..^".height".Length];
                }

                if (!layersByName.TryGetValue(candidateLayer, out var layer))
                {
                    throw new PatinaIrException(
                        $"PatinaParamBinding '{binding.Name}': unknown layer '{candidateLayer}' in TargetPath '{binding.TargetPath}'. Available layers: {availableLayers}.");
                }

                layerName = layer.Name;
                if (rawParam is "thickness" or "depth")
                {
                    rawParam = "amount";
                }

                if (rawParam is "weight" or "blend_albedo")
                {
                    targetNodeId = $"{layer.NodeId}:albedo";
                    paramName = rawParam == "blend_albedo" ? "mode" : "weight";
                }
                else
                {
                    targetNodeId = $"{layer.NodeId}:h";
                    paramName = rawParam;
                }
            }
            else
            {
                var dot = binding.TargetPath.LastIndexOf('.');
                if (dot <= 0 || dot == binding.TargetPath.Length - 1)
                {
                    throw new PatinaIrException(
                        $"PatinaParamBinding '{binding.Name}': invalid TargetPath '{binding.TargetPath}'. Expected '<nodeId>.<param>', '<varName>.<param>', or 'layer:<layerName>.<param>'.");
                }

                var prefix = binding.TargetPath[..dot];
                paramName = binding.TargetPath[(dot + 1)..];

                if (expandedById.ContainsKey(prefix))
                {
                    targetNodeId = prefix;
                }
                else if (sourceDoc.Names.TryGetValue(prefix, out var namedRef))
                {
                    targetNodeId = namedRef.NodeId;
                    if (!expandedById.ContainsKey(targetNodeId))
                    {
                        throw new PatinaIrException(
                            $"PatinaParamBinding '{binding.Name}': variable '{prefix}' resolves to '{targetNodeId}' which is a bundle, not a field node.");
                    }
                }
                else
                {
                    var knownHint = sourceById.ContainsKey(prefix)
                        ? $"'{prefix}' is an expanded bundle node (use 'layer:<name>.<param>' for layers)"
                        : $"unknown node or variable '{prefix}'";
                    throw new PatinaIrException(
                        $"PatinaParamBinding '{binding.Name}': {knownHint} in TargetPath '{binding.TargetPath}'. Available names: {availableNames}; layers: {availableLayers}.");
                }
            }

            if (!expandedById.TryGetValue(targetNodeId, out var targetNode))
            {
                throw new PatinaIrException(
                    $"PatinaParamBinding '{binding.Name}': target node '{targetNodeId}' not found in expanded graph.");
            }

            var decl = PatinaNodeCatalog.GetDecl(targetNode.Type, expandedDoc.Own);
            if (!decl.ParamsByName.TryGetValue(paramName, out var pDecl))
            {
                var availParams = decl.Params.Count > 0 ? string.Join(", ", decl.Params.Select(p => p.Name)) : "<none>";
                throw new PatinaIrException(
                    $"PatinaParamBinding '{binding.Name}': node '{targetNode.Id}' (type '{targetNode.Type}') has no parameter '{paramName}'. Available parameters: {availParams}.");
            }

            result[binding.Name] = new PatinaResolvedBinding(binding, targetNode.Id, paramName, pDecl.Kind, layerName);
        }

        return result;
    }
}

internal sealed record PatinaSurfaceChannelCheck(
    PatinaNodeRef Ref,
    PatinaFieldType ExpectedType,
    string SurfaceId,
    string Channel);

internal sealed record PatinaStackExpanded(
    PatinaIrDocument Doc,
    IReadOnlyList<PatinaLayerInfo> Layers,
    PatinaMaterialInfo? Material,
    IReadOnlyList<PatinaSurfaceChannelCheck> ChannelTypes);

/// <summary>
/// Clean C# port of patina/core/stack.py (skipping stack_stats diagnostic dispatches).
/// Expands surface, layer, below, and material bundles into primitive field nodes.
/// </summary>
internal static class PatinaStackExpander
{
    private static readonly string[] BundleTypes = ["surface", "layer", "below", "material"];
    private static readonly string[] StateChannels = ["height", "albedo", "roughness", "metallic", "emissive", "opacity"];
    private static readonly string[] ColourChannels = ["albedo", "roughness", "metallic", "emissive", "opacity"];
    private static readonly string[] DerivedChannels = ["normal", "ao", "curvature"];
    private static readonly string[] SurfaceChannels = ["albedo", "roughness", "metallic", "height", "emissive", "opacity", "detail"];
    private static readonly string[] MaterialChannels = ["albedo", "roughness", "metallic", "height", "normal", "ao", "emissive", "opacity"];
    private static readonly string[] BlendModes = ["normal", "multiply"];
    private static readonly string[] HeightModes = ["add", "subtract", "height_max", "height_min", "height_blend", "replace", "keep"];
    private static readonly string[] OptionalHeightParams = ["follow", "fillet", "covers", "ragged"];

    public static PatinaStackExpanded Expand(PatinaIrDocument doc, PatinaNormalConvention normalConvention)
    {
        if (!doc.Nodes.Any(n => BundleTypes.Contains(n.Type, StringComparer.Ordinal)))
        {
            return new PatinaStackExpanded(doc, [], null, []);
        }

        var defaultOut = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in doc.Nodes)
        {
            if (BundleTypes.Contains(r.Type, StringComparer.Ordinal))
            {
                defaultOut[r.Id] = r.Type switch
                {
                    "surface" => "out",
                    "layer" => "stack",
                    "below" => "out",
                    "material" => "albedo",
                    _ => "out",
                };
            }
        }

        var mats = doc.Nodes.Where(n => n.Type == "material").ToList();
        if (mats.Count > 1)
        {
            throw new PatinaIrException($"Node '{mats[1].Id}' (type 'material'): document has more than one material node.");
        }

        float relief = 0.01f;
        bool wrap = doc.Wrap;
        float aoRadius = 0.05f;
        float[]? fixedRange = null;
        object? tileSize = null;
        string tileMode = doc.Tile;

        if (mats.Count == 1)
        {
            var mp = mats[0].Params;
            string[] allowedMaterialParams = ["relief", "wrap", "ao_radius", "height_range", "tile_size", "tile"];
            var unknownMaterialParams = mp.Keys
                .Where(k => !allowedMaterialParams.Contains(k, StringComparer.Ordinal))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            if (unknownMaterialParams.Count > 0)
            {
                throw new PatinaIrException(
                    $"Node '{mats[0].Id}' (type 'material'): unknown parameter(s) [{string.Join(", ", unknownMaterialParams)}].");
            }
            if (mp.TryGetValue("relief", out var relVal))
            {
                relief = (float)PatinaGraph.AsFiniteDouble(relVal, mats[0].Id, "material", "relief");
                if (relief < 0.0f || relief > 0.5f)
                {
                    throw new PatinaIrException($"Node '{mats[0].Id}' (type 'material'): relief {relief} is outside [0, 0.5].");
                }
            }
            if (mp.TryGetValue("ao_radius", out var aoVal))
            {
                aoRadius = (float)PatinaGraph.AsFiniteDouble(aoVal, mats[0].Id, "material", "ao_radius");
                if (aoRadius < 0.005f || aoRadius > 0.25f)
                {
                    throw new PatinaIrException($"Node '{mats[0].Id}' (type 'material'): ao_radius {aoRadius} is outside [0.005, 0.25].");
                }
            }
            if (mp.TryGetValue("wrap", out var wrapVal))
            {
                if (wrapVal is not bool wb)
                {
                    throw new PatinaIrException($"Node '{mats[0].Id}' (type 'material'): wrap must be true or false.");
                }
                wrap = wb;
            }
            if (mp.TryGetValue("tile", out var tmVal))
            {
                if (tmVal is not string tsStr || tsStr is not ("xy" or "x" or "none"))
                {
                    throw new PatinaIrException($"Node '{mats[0].Id}' (type 'material'): tile must be 'xy', 'x', or 'none'.");
                }
                tileMode = tsStr;
            }
            if (mp.TryGetValue("tile_size", out tileSize) && tileSize is not null)
            {
                if (tileSize is IReadOnlyList<object?> tsList)
                {
                    if (tsList.Count != 2)
                    {
                        throw new PatinaIrException(
                            $"Node '{mats[0].Id}' (type 'material'): tile_size must be a number or 2-element pair.");
                    }
                    var tx = PatinaGraph.AsFiniteDouble(tsList[0], mats[0].Id, "material", "tile_size[0]");
                    var ty = PatinaGraph.AsFiniteDouble(tsList[1], mats[0].Id, "material", "tile_size[1]");
                    if (tx < 0.001 || tx > 1000.0 || ty < 0.001 || ty > 1000.0)
                    {
                        throw new PatinaIrException(
                            $"Node '{mats[0].Id}' (type 'material'): tile_size [{tx}, {ty}] components must be in [0.001, 1000].");
                    }
                    var ratio = ty / tx;
                    if (ratio < 0.01 || ratio > 100.0)
                    {
                        throw new PatinaIrException(
                            $"Node '{mats[0].Id}' (type 'material'): tile_size [{tx}, {ty}] aspect ratio {ratio} must be in [0.01, 100].");
                    }
                }
                else
                {
                    var ts = PatinaGraph.AsFiniteDouble(tileSize, mats[0].Id, "material", "tile_size");
                    if (ts < 0.001 || ts > 1000.0)
                    {
                        throw new PatinaIrException(
                            $"Node '{mats[0].Id}' (type 'material'): tile_size {ts} must be in [0.001, 1000].");
                    }
                }
            }
            if (mp.TryGetValue("height_range", out var hrVal))
            {
                if (hrVal is not IReadOnlyList<object?> hrList || hrList.Count != 2)
                {
                    throw new PatinaIrException($"Node '{mats[0].Id}' (type 'material'): height_range must be a pair of numbers.");
                }
                var lo = (float)PatinaGraph.AsFiniteDouble(hrList[0], mats[0].Id, "material", "height_range[0]");
                var hi = (float)PatinaGraph.AsFiniteDouble(hrList[1], mats[0].Id, "material", "height_range[1]");
                if (!(lo < hi) || lo < -10000f || hi > 10000f)
                {
                    throw new PatinaIrException($"Node '{mats[0].Id}' (type 'material'): invalid height_range [{lo}, {hi}].");
                }
                fixedRange = [lo, hi];
            }
        }

        var atlas = !wrap;
        var aspect = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!atlas && tileSize is IReadOnlyList<object?> tsPair && tsPair.Count == 2)
        {
            var tx = PatinaGraph.AsFiniteDouble(tsPair[0], mats[0].Id, "material", "tile_size[0]");
            var ty = PatinaGraph.AsFiniteDouble(tsPair[1], mats[0].Id, "material", "tile_size[1]");
            if (tx != ty)
            {
                aspect["aspect"] = ty / tx;
            }
        }

        var feedsAvail = new HashSet<string>(doc.AtlasFeeds ?? [], StringComparer.Ordinal);
        if (atlas && mats.Count == 1)
        {
            string[] needed = ["mesh:frame_t", "mesh:frame_b", "mesh:normal_ws", "mesh:coverage"];
            if (!needed.All(feedsAvail.Contains))
            {
                throw new PatinaIrException(
                    $"Node '{mats[0].Id}' (type 'material'): wrap=false (atlas material) requires mesh atlas feeds.");
            }
        }
        var doFill = atlas && doc.AtlasFill;

        var outNodes = new List<PatinaIrNode>();
        var refMap = new Dictionary<PatinaNodeRef, PatinaNodeRef>();
        var surfaces = new Dictionary<string, Dictionary<string, PatinaNodeRef>>(StringComparer.Ordinal);
        var states = new Dictionary<PatinaNodeRef, Dictionary<string, PatinaNodeRef>>();
        var stateOwners = new Dictionary<Dictionary<string, PatinaNodeRef>, string>();
        var allLayers = new List<PatinaLayerInfo>();
        var byId = doc.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);

        string Emit(string nid, string typ, Dictionary<string, object?> paramDict, Dictionary<string, PatinaNodeRef?> inputs)
        {
            var decl = PatinaNodeCatalog.GetDecl(typ, doc.Own);
            var cleanInputs = new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal);
            foreach (var (k, v) in inputs)
            {
                if (v.HasValue)
                {
                    cleanInputs[k] = v.Value;
                }
            }
            outNodes.Add(new PatinaIrNode(nid, typ, decl.Version, paramDict, cleanInputs));
            return nid;
        }

        PatinaNodeRef Norm(PatinaNodeRef r)
        {
            if (defaultOut.TryGetValue(r.NodeId, out var defOut) && r.Port == "out")
            {
                return new PatinaNodeRef(r.NodeId, defOut);
            }
            return r;
        }

        PatinaNodeRef MapRef(PatinaNodeRef r)
        {
            var n = Norm(r);
            return refMap.TryGetValue(n, out var mapped) ? mapped : n;
        }

        Dictionary<string, PatinaNodeRef> StateOf(PatinaNodeRef rawRef, string ownerId)
        {
            var r = Norm(rawRef);
            if (states.TryGetValue(r, out var existing))
            {
                return existing;
            }

            if (!surfaces.TryGetValue(r.NodeId, out var surf))
            {
                throw new PatinaIrException($"Node '{ownerId}': '{rawRef}' is not a surface or layer stack.");
            }

            var st = new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal);
            foreach (var ch in StateChannels)
            {
                if (surf.TryGetValue(ch, out var chRef))
                {
                    st[ch] = chRef;
                }
                else
                {
                    if (ch is "albedo" or "emissive")
                    {
                        var col = ch == "albedo"
                            ? new List<object?> { 0.5d, 0.5d, 0.5d }
                            : new List<object?> { 0.0d, 0.0d, 0.0d };
                        var cid = Emit($"{r.NodeId}:def_{ch}", "const_color", new() { ["value"] = col }, []);
                        st[ch] = new PatinaNodeRef(cid, "out");
                    }
                    else
                    {
                        var val = ch switch
                        {
                            "roughness" => 0.5d,
                            "opacity" => 1.0d,
                            _ => 0.0d,
                        };
                        var cid = Emit($"{r.NodeId}:def_{ch}", "const_gray", new() { ["value"] = val }, []);
                        st[ch] = new PatinaNodeRef(cid, "out");
                    }
                }
            }
            if (surf.TryGetValue("detail", out var detailRef))
            {
                st["detail"] = detailRef;
            }
            states[r] = st;
            stateOwners[st] = r.NodeId;
            return st;
        }

        PatinaNodeRef Derive(Dictionary<string, PatinaNodeRef> state, string part, string? ownerOverride = null)
        {
            var key = "_" + part;
            if (state.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var owner = ownerOverride ?? stateOwners[state];
            var h = state["height"];
            PatinaNodeRef derived;

            if (atlas && part == "normal")
            {
                var nid = Emit($"{owner}:nrm", "atlas_normal", [], new()
                {
                    ["height"] = h,
                    ["frame_t"] = new PatinaNodeRef("mesh:frame_t", "out"),
                    ["frame_b"] = new PatinaNodeRef("mesh:frame_b", "out"),
                    ["normal_ws"] = new PatinaNodeRef("mesh:normal_ws", "out"),
                });
                derived = new PatinaNodeRef(nid, "out");
            }
            else if (atlas && part == "ao")
            {
                var aoId = Emit($"{owner}:ao", "ao", new() { ["relief"] = (double)relief, ["radius"] = (double)aoRadius },
                    new() { ["height"] = h });
                derived = new PatinaNodeRef(aoId, "out");
                if (feedsAvail.Contains("mesh:ao"))
                {
                    var mulId = Emit($"{owner}:ao_mesh", "mul", [], new()
                    {
                        ["a"] = derived,
                        ["b"] = new PatinaNodeRef("mesh:ao", "out"),
                    });
                    derived = new PatinaNodeRef(mulId, "out");
                }
            }
            else if (part == "normal" && state.TryGetValue("detail", out var detailRef))
            {
                var p = new Dictionary<string, object?>(aspect) { ["relief"] = (double)relief };
                var nid = Emit($"{owner}:nrm", "stack_detail_normal", p, new()
                {
                    ["height"] = h,
                    ["detail"] = detailRef,
                });
                derived = new PatinaNodeRef(nid, "out");
            }
            else if (part == "normal")
            {
                var convStr = normalConvention == PatinaNormalConvention.DirectX ? "dx" : "gl";
                var p = new Dictionary<string, object?>(aspect) { ["relief"] = (double)relief, ["convention"] = convStr };
                var encId = Emit($"{owner}:nrm_enc", "normal_from_height", p, new() { ["height"] = h });
                var decId = Emit($"{owner}:nrm", "stack_decode_normal", [], new() { ["enc"] = new PatinaNodeRef(encId, "out") });
                derived = new PatinaNodeRef(decId, "out");
            }
            else if (part == "ao")
            {
                var p = new Dictionary<string, object?>(aspect) { ["relief"] = (double)relief, ["radius"] = (double)aoRadius };
                var aoId = Emit($"{owner}:ao", "ao", p, new() { ["height"] = h });
                derived = new PatinaNodeRef(aoId, "out");
            }
            else // curvature
            {
                var curId = Emit($"{owner}:curv", "curvature", [], new() { ["height"] = h });
                derived = new PatinaNodeRef(curId, "signed");
            }

            state[key] = derived;
            return derived;
        }

        bool IsZero(PatinaNodeRef r)
        {
            var stack = new Stack<PatinaNodeRef>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            stack.Push(r);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (!seen.Add(cur.NodeId) || !byId.TryGetValue(cur.NodeId, out var rec))
                {
                    continue;
                }
                if (rec.Type == "const_gray" && rec.Params.TryGetValue("value", out var v))
                {
                    if ((v is double d && d == 0.0) || (v is long l && l == 0))
                    {
                        return true;
                    }
                }
                else if (rec.Type == "mul")
                {
                    foreach (var inp in rec.Inputs.Values)
                    {
                        stack.Push(inp);
                    }
                }
            }
            return false;
        }

        var layerNames = new HashSet<string>(StringComparer.Ordinal);
        var channelTypes = new List<PatinaSurfaceChannelCheck>();
        Dictionary<string, PatinaNodeRef>? finalState = null;
        Dictionary<string, PatinaNodeRef>? baseState = null;
        PatinaMaterialInfo? materialInfo = null;

        foreach (var rec in doc.Nodes)
        {
            if (rec.Type == "surface")
            {
                var bad = rec.Inputs.Keys.Where(k => !SurfaceChannels.Contains(k, StringComparer.Ordinal)).ToList();
                if (bad.Count > 0)
                {
                    throw new PatinaIrException($"Node '{rec.Id}' (type 'surface'): unknown channel(s) {string.Join(", ", bad)}.");
                }
                var mappedSurf = rec.Inputs.ToDictionary(kv => kv.Key, kv => MapRef(kv.Value), StringComparer.Ordinal);
                surfaces[rec.Id] = mappedSurf;
                foreach (var (ch, chRef) in mappedSurf)
                {
                    var expected = ch switch
                    {
                        "albedo" or "emissive" => PatinaFieldType.Color,
                        "detail" => PatinaFieldType.Vec2,
                        _ => PatinaFieldType.Gray,
                    };
                    channelTypes.Add(new PatinaSurfaceChannelCheck(chRef, expected, rec.Id, ch));
                }
            }
            else if (rec.Type == "layer")
            {
                if (!rec.Inputs.TryGetValue("below", out var belowRaw) ||
                    !rec.Inputs.TryGetValue("surface", out var surfRaw))
                {
                    throw new PatinaIrException($"Node '{rec.Id}' (type 'layer'): requires 'below' and 'surface' inputs.");
                }
                if (!rec.Params.TryGetValue("name", out var nameObj) || nameObj is not string layerName || string.IsNullOrEmpty(layerName))
                {
                    throw new PatinaIrException($"Node '{rec.Id}' (type 'layer'): params.name must be a non-empty string.");
                }
                if (!layerNames.Add(layerName))
                {
                    throw new PatinaIrException($"Node '{rec.Id}' (type 'layer'): duplicate layer name '{layerName}'.");
                }

                var below = StateOf(belowRaw, rec.Id);
                var belowOwner = stateOwners[below];
                var snid = Norm(surfRaw).NodeId;
                if (!surfaces.TryGetValue(snid, out var surf))
                {
                    throw new PatinaIrException($"Node '{rec.Id}' (layer '{layerName}'): surface '{surfRaw}' is not a surface.");
                }

                var hp = ParseHeightParams(
                    rec.Params.TryGetValue("height", out var hObj)
                        ? hObj
                        : new Dictionary<string, object?>(StringComparer.Ordinal) { ["mode"] = "keep" },
                    rec.Id,
                    layerName);

                var opacity = 1.0d;
                if (rec.Params.TryGetValue("opacity", out var opVal))
                {
                    opacity = PatinaGraph.AsFiniteDouble(opVal, rec.Id, "layer", "opacity");
                    if (opacity < 0.0d || opacity > 1.0d)
                    {
                        throw new PatinaIrException(
                            $"Node '{rec.Id}' (layer '{layerName}'): opacity {opacity} is outside [0, 1].");
                    }
                }
                hp["opacity"] = opacity;

                var small = rec.Params.TryGetValue("small", out var smVal) && smVal is bool sb && sb;
                var blendAlbedo = "normal";
                if (rec.Params.TryGetValue("blend_albedo", out var baVal))
                {
                    if (baVal is not string bas || !BlendModes.Contains(bas, StringComparer.Ordinal))
                    {
                        throw new PatinaIrException($"Node '{rec.Id}' (layer '{layerName}'): invalid blend_albedo '{baVal}'.");
                    }
                    blendAlbedo = bas;
                }

                PatinaNodeRef? mask = rec.Inputs.TryGetValue("mask", out var maskRaw) ? MapRef(maskRaw) : null;
                PatinaNodeRef? guide = null;
                PatinaNodeRef? profile = surf.TryGetValue("height", out var sh) ? sh : null;

                var covers = (double)hp["covers"]!;
                var ragged = (double)hp["ragged"]!;
                var follow = (double)hp["follow"]!;
                hp.Remove("covers");
                hp.Remove("ragged");
                hp.Remove("follow");

                var off = (covers > 0 && covers < 1e-5) ||
                          (rec.Inputs.TryGetValue("mask", out var mr) &&
                           byId.TryGetValue(mr.NodeId, out var mNode) &&
                           mNode.Type == "mul" &&
                           IsZero(mr));

                if (follow > 0)
                {
                    var b1 = Emit($"{rec.Id}:soft1", "blur", new() { ["sigma"] = follow }, new() { ["x"] = below["height"] });
                    var b2 = Emit($"{rec.Id}:soft2", "max", [], new() { ["a"] = below["height"], ["b"] = new PatinaNodeRef(b1, "out") });
                    var b3 = Emit($"{rec.Id}:soft", "blur", new() { ["sigma"] = follow }, new() { ["x"] = new PatinaNodeRef(b2, "out") });
                    guide = new PatinaNodeRef(b3, "out");
                }

                if (rec.Inputs.TryGetValue("height_level", out var hlRaw))
                {
                    var lift = MapRef(hlRaw);
                    guide = guide is null
                        ? lift
                        : new PatinaNodeRef(Emit($"{rec.Id}:lift", "add", [], new() { ["a"] = guide, ["b"] = lift }), "out");
                }

                if (rec.Inputs.TryGetValue("height_scale", out var hsRaw))
                {
                    var gain = MapRef(hsRaw);
                    profile = profile is null
                        ? gain
                        : new PatinaNodeRef(Emit($"{rec.Id}:gain", "mul", [], new() { ["a"] = profile, ["b"] = gain }), "out");
                }

                if (covers > 0 || ragged > 0)
                {
                    var noiseId = Emit($"{rec.Id}:ragged", "fbm",
                        new() { ["freq"] = 12L, ["octaves"] = 7L, ["gain"] = 0.6d, ["seed"] = (long)(101 + 7 * allLayers.Count) },
                        []);
                    var profRef = profile ?? new PatinaNodeRef(Emit($"{rec.Id}:one", "const_gray", new() { ["value"] = 1.0d }, []), "out");
                    var guideRef = guide ?? new PatinaNodeRef(Emit($"{rec.Id}:zero", "const_gray", new() { ["value"] = 0.0d }, []), "out");
                    var share = ((string)hp["mode"]!) == "height_min" ? 1.0d - covers : covers;
                    var settleId = Emit($"{rec.Id}:settle", "stack_settle",
                        new() { ["scale"] = hp["scale"], ["share"] = share, ["find"] = covers > 0, ["ragged"] = ragged },
                        new()
                        {
                            ["below"] = below["height"],
                            ["noise"] = new PatinaNodeRef(noiseId, "out"),
                            ["profile"] = profRef,
                            ["guide"] = guideRef,
                        });
                    guide = new PatinaNodeRef(settleId, "out");
                }

                var hId = Emit($"{rec.Id}:h", "stack_height", hp, new()
                {
                    ["below"] = below["height"],
                    ["mask"] = mask,
                    ["profile"] = profile,
                    ["guide"] = guide,
                });

                var st = new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal);
                foreach (var (k, v) in below)
                {
                    if (!k.StartsWith('_'))
                    {
                        st[k] = v;
                    }
                }

                var writes = new List<string>();
                if ((string)hp["mode"]! != "keep")
                {
                    st["height"] = new PatinaNodeRef(hId, "height");
                    writes.Add("height");
                }

                var alphaRef = new PatinaNodeRef(hId, "alpha");
                var maskOutRef = new PatinaNodeRef(hId, "mask");

                foreach (var ch in ColourChannels)
                {
                    if (surf.TryGetValue(ch, out var topRef))
                    {
                        var mode = ch == "albedo" ? blendAlbedo : "normal";
                        var mixId = Emit($"{rec.Id}:{ch}", "stack_mix",
                            new() { ["weight"] = 1.0d, ["mode"] = mode },
                            new() { ["below"] = below[ch], ["top"] = topRef, ["alpha"] = alphaRef });
                        st[ch] = new PatinaNodeRef(mixId, "out");
                        writes.Add(ch);
                    }
                }

                var hasBd = below.TryGetValue("detail", out var bd);
                var hasTd = surf.TryGetValue("detail", out var td);
                if (hasTd && hasBd)
                {
                    var dd = Emit($"{rec.Id}:detail_d", "sub", [], new() { ["a"] = td, ["b"] = bd });
                    var dm = Emit($"{rec.Id}:detail_m", "mul", [], new() { ["a"] = new PatinaNodeRef(dd, "out"), ["b"] = alphaRef });
                    var dAdd = Emit($"{rec.Id}:detail", "add", [], new() { ["a"] = bd, ["b"] = new PatinaNodeRef(dm, "out") });
                    st["detail"] = new PatinaNodeRef(dAdd, "out");
                }
                else if (hasTd)
                {
                    var dMul = Emit($"{rec.Id}:detail", "mul", [], new() { ["a"] = td, ["b"] = alphaRef });
                    st["detail"] = new PatinaNodeRef(dMul, "out");
                }
                else if (hasBd && (string)hp["mode"]! != "keep")
                {
                    var one = Emit($"{rec.Id}:detail_one", "const_gray", new() { ["value"] = 1.0d }, []);
                    var keep = Emit($"{rec.Id}:detail_keep", "sub", [], new() { ["a"] = new PatinaNodeRef(one, "out"), ["b"] = alphaRef });
                    var dMul = Emit($"{rec.Id}:detail", "mul", [], new() { ["a"] = bd, ["b"] = new PatinaNodeRef(keep, "out") });
                    st["detail"] = new PatinaNodeRef(dMul, "out");
                }

                var stackRef = new PatinaNodeRef(rec.Id, "stack");
                states[stackRef] = st;
                stateOwners[st] = rec.Id;
                refMap[new PatinaNodeRef(rec.Id, "mask")] = maskOutRef;
                refMap[new PatinaNodeRef(rec.Id, "alpha")] = alphaRef;

                allLayers.Add(new PatinaLayerInfo(
                    layerName,
                    allLayers.Count,
                    rec.Id,
                    (string)hp["mode"]!,
                    writes,
                    maskOutRef,
                    alphaRef,
                    st,
                    belowOwner,
                    small,
                    off));
            }
            else if (rec.Type == "below")
            {
                if (!rec.Inputs.TryGetValue("stack", out var stackRaw))
                {
                    throw new PatinaIrException($"Node '{rec.Id}' (type 'below'): input 'stack' is not connected.");
                }
                var ch = rec.Params.TryGetValue("channel", out var chVal) && chVal is string chStr ? chStr : "height";
                var st = StateOf(stackRaw, rec.Id);
                if (StateChannels.Contains(ch, StringComparer.Ordinal))
                {
                    refMap[new PatinaNodeRef(rec.Id, "out")] = st[ch];
                }
                else if (DerivedChannels.Contains(ch, StringComparer.Ordinal))
                {
                    refMap[new PatinaNodeRef(rec.Id, "out")] = Derive(st, ch);
                }
                else
                {
                    throw new PatinaIrException($"Node '{rec.Id}' (type 'below'): unknown channel '{ch}'.");
                }
            }
            else if (rec.Type == "material")
            {
                if (!rec.Inputs.TryGetValue("stack", out var srcRaw) && !rec.Inputs.TryGetValue("base", out srcRaw))
                {
                    throw new PatinaIrException($"Node '{rec.Id}' (type 'material'): input 'stack' is not connected.");
                }

                var fin = StateOf(srcRaw, rec.Id);
                baseState ??= fin;
                var hFin = fin["height"];
                if (doFill)
                {
                    var fillH = Emit($"{rec.Id}:fill_height", "atlas_fill", [], new() { ["x"] = hFin });
                    hFin = new PatinaNodeRef(fillH, "out");
                }

                var hnId = Emit($"{rec.Id}:hn", "stack_hnorm", [], new() { ["h"] = hFin });
                var chans = new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal);
                foreach (var ch in ColourChannels)
                {
                    chans[ch] = fin[ch];
                }
                chans["height"] = new PatinaNodeRef(hnId, "out");

                if (fixedRange is not null)
                {
                    var hrId = Emit($"{rec.Id}:hr", "stack_hrange",
                        new() { ["lo"] = (double)fixedRange[0], ["hi"] = (double)fixedRange[1] },
                        new() { ["h"] = hFin });
                    chans["height"] = new PatinaNodeRef(hrId, "out");
                }

                chans["normal"] = Derive(fin, "normal", rec.Id);
                chans["ao"] = Derive(fin, "ao", rec.Id);

                if (doFill)
                {
                    foreach (var ch in ColourChannels.Concat(["normal", "ao"]))
                    {
                        var fId = Emit($"{rec.Id}:fill_{ch}", "atlas_fill", [], new() { ["x"] = chans[ch] });
                        chans[ch] = new PatinaNodeRef(fId, "out");
                    }
                }

                foreach (var ch in MaterialChannels)
                {
                    refMap[new PatinaNodeRef(rec.Id, ch)] = chans[ch];
                }

                finalState = fin;
                materialInfo = new PatinaMaterialInfo(
                    rec.Id,
                    relief,
                    wrap,
                    aoRadius,
                    new PatinaNodeRef(hnId, "range"),
                    fixedRange,
                    atlas,
                    doFill,
                    fin.ContainsKey("detail") && !atlas,
                    tileSize,
                    tileMode);
            }
            else
            {
                var remappedInputs = rec.Inputs.ToDictionary(kv => kv.Key, kv => MapRef(kv.Value), StringComparer.Ordinal);
                outNodes.Add(rec with { Inputs = remappedInputs });
            }
        }

        // Order material chain layers (skipping stack_stats as specified by Cut P1a).
        var layersByNode = allLayers.ToDictionary(l => l.NodeId, StringComparer.Ordinal);
        List<PatinaLayerInfo> chainLayers;
        if (finalState is not null)
        {
            var chain = new List<PatinaLayerInfo>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var cur = stateOwners[finalState];
            while (layersByNode.TryGetValue(cur, out var layer) && visited.Add(cur))
            {
                chain.Add(layer);
                cur = layer.BelowNodeId;
            }
            chain.Reverse();
            chainLayers = new List<PatinaLayerInfo>(chain.Count);
            for (var i = 0; i < chain.Count; i++)
            {
                chainLayers.Add(chain[i] with { Index = i });
            }
        }
        else
        {
            chainLayers = allLayers;
        }

        var flatOutputs = new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal);
        foreach (var (k, v) in doc.Outputs)
        {
            flatOutputs[k] = MapRef(v);
        }

        if (materialInfo is not null)
        {
            foreach (var ch in PatinaGraph.CanonicalMaterialOutputs)
            {
                if (!flatOutputs.ContainsKey(ch) &&
                    refMap.TryGetValue(new PatinaNodeRef(materialInfo.NodeId, ch), out var matChRef))
                {
                    flatOutputs[ch] = matChRef;
                }
            }
        }

        var flatNames = new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal);
        foreach (var (k, v) in doc.Names)
        {
            var mapped = MapRef(v);
            if (!defaultOut.ContainsKey(mapped.NodeId))
            {
                flatNames[k] = mapped;
            }
        }

        var flatDoc = doc with
        {
            Nodes = outNodes,
            Outputs = flatOutputs,
            Names = flatNames,
        };

        return new PatinaStackExpanded(flatDoc, chainLayers, materialInfo, channelTypes);
    }

    private static Dictionary<string, object?> ParseHeightParams(object? hObj, string nid, string layerName)
    {
        if (hObj is not IReadOnlyDictionary<string, object?> hDict ||
            !hDict.TryGetValue("mode", out var modeObj) ||
            modeObj is not string mode ||
            !HeightModes.Contains(mode, StringComparer.Ordinal))
        {
            throw new PatinaIrException($"Node '{nid}' (layer '{layerName}'): params.height must be an object with valid 'mode'.");
        }

        var allowed = GetAllowedHeightParams(mode);
        foreach (var k in hDict.Keys)
        {
            if (k != "mode" && !allowed.ContainsKey(k))
            {
                throw new PatinaIrException($"Node '{nid}' (layer '{layerName}'): height mode '{mode}' has no parameter '{k}'.");
            }
        }

        var vals = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (pn, spec) in allowed)
        {
            var v = hDict.TryGetValue(pn, out var raw)
                ? PatinaGraph.AsFiniteDouble(raw, nid, "layer", $"height.{pn}")
                : spec.Default;
            if (OptionalHeightParams.Contains(pn, StringComparer.Ordinal) && (v < spec.Lo || v > spec.Hi))
            {
                throw new PatinaIrException($"Node '{nid}' (layer '{layerName}'): {mode}.{pn}={v} is outside [{spec.Lo}, {spec.Hi}].");
            }
            vals[pn] = v;
        }

        var outParams = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["mode"] = mode,
            ["amount"] = 1.0d,
            ["level"] = 0.0d,
            ["scale"] = 1.0d,
            ["range"] = 1.0d,
            ["softness"] = 0.0d,
            ["follow"] = 0.0d,
            ["fillet"] = 0.0d,
            ["covers"] = 0.0d,
            ["ragged"] = 0.0d,
        };

        if (mode == "add")
        {
            outParams["amount"] = vals["thickness"];
        }
        else if (mode == "subtract")
        {
            outParams["amount"] = vals["depth"];
        }
        else
        {
            foreach (var k in new[] { "level", "scale", "range", "softness", "follow", "fillet", "covers", "ragged" })
            {
                if (vals.TryGetValue(k, out var dv))
                {
                    outParams[k] = dv;
                }
            }
        }

        return outParams;
    }

    private static Dictionary<string, (double Default, double Lo, double Hi)> GetAllowedHeightParams(string mode) => mode switch
    {
        "add" => new(StringComparer.Ordinal) { ["thickness"] = (1.0, 0.0, 100.0) },
        "subtract" => new(StringComparer.Ordinal) { ["depth"] = (1.0, 0.0, 100.0) },
        "height_max" => new(StringComparer.Ordinal)
        {
            ["level"] = (0.0, -100.0, 100.0),
            ["scale"] = (1.0, -100.0, 100.0),
            ["softness"] = (0.0, 0.0, 100.0),
            ["follow"] = (0.0, 0.0, 0.12),
            ["fillet"] = (0.0, 0.0, 100.0),
            ["covers"] = (0.0, 0.0, 1.0),
            ["ragged"] = (0.0, 0.0, 4.0),
        },
        "height_min" => new(StringComparer.Ordinal)
        {
            ["level"] = (0.0, -100.0, 100.0),
            ["scale"] = (1.0, -100.0, 100.0),
            ["softness"] = (0.0, 0.0, 100.0),
            ["covers"] = (0.0, 0.0, 1.0),
            ["ragged"] = (0.0, 0.0, 4.0),
        },
        "height_blend" => new(StringComparer.Ordinal)
        {
            ["level"] = (0.0, -100.0, 100.0),
            ["scale"] = (1.0, -100.0, 100.0),
            ["range"] = (1.0, 0.0, 100.0),
            ["softness"] = (0.1, 0.0, 100.0),
            ["follow"] = (0.0, 0.0, 0.12),
            ["covers"] = (0.0, 0.0, 1.0),
            ["ragged"] = (0.0, 0.0, 4.0),
        },
        "replace" => new(StringComparer.Ordinal)
        {
            ["level"] = (0.0, -100.0, 100.0),
            ["scale"] = (1.0, -100.0, 100.0),
            ["follow"] = (0.0, 0.0, 0.12),
        },
        _ => new(StringComparer.Ordinal),
    };
}

internal sealed record PatinaParamDecl(string Name, string Kind, double? Min, double? Max, string[]? Choices, bool IsRequired = false);

internal sealed class PatinaNodeDecl
{
    public PatinaNodeDecl(
        string name,
        int version,
        string defaultOutput,
        IReadOnlyDictionary<string, string> requiredInputs,
        IReadOnlyDictionary<string, string> optionalInputs,
        IReadOnlyDictionary<string, string> outputs,
        IReadOnlyList<PatinaParamDecl> @params)
    {
        Name = name;
        Version = version;
        DefaultOutput = defaultOutput;
        RequiredInputs = requiredInputs;
        OptionalInputs = optionalInputs;
        var all = new Dictionary<string, string>(requiredInputs, StringComparer.Ordinal);
        foreach (var (k, v) in optionalInputs)
        {
            all[k] = v;
        }
        AllInputs = all;
        Outputs = outputs;
        Params = @params;
        ParamsByName = @params.ToDictionary(p => p.Name, StringComparer.Ordinal);
    }

    public string Name { get; }
    public int Version { get; }
    public string DefaultOutput { get; }
    public IReadOnlyDictionary<string, string> RequiredInputs { get; }
    public IReadOnlyDictionary<string, string> OptionalInputs { get; }
    public IReadOnlyDictionary<string, string> AllInputs { get; }
    public IReadOnlyDictionary<string, string> Outputs { get; }
    public IReadOnlyList<PatinaParamDecl> Params { get; }
    public IReadOnlyDictionary<string, PatinaParamDecl> ParamsByName { get; }
}

internal static class PatinaNodeCatalog
{
    private static readonly HashSet<string> Bundles = new(StringComparer.Ordinal)
    {
        "surface", "layer", "below", "material",
    };

    private static readonly Dictionary<string, PatinaNodeDecl> Decls = BuildCatalog();

    public static bool IsBundle(string type) => Bundles.Contains(type);

    public static bool IsKnownType(string type, IReadOnlyDictionary<string, PatinaOwnNodeDef>? own = null) =>
        Bundles.Contains(type) || Decls.ContainsKey(type) || (own is not null && own.ContainsKey(type));

    public static string GetDefaultOutput(string type, IReadOnlyDictionary<string, PatinaOwnNodeDef>? own = null)
    {
        if (type is "surface" or "below") return "out";
        if (type == "layer") return "stack";
        if (type == "material") return "albedo";
        if (Decls.TryGetValue(type, out var d)) return d.DefaultOutput;
        if (own is not null && own.TryGetValue(type, out var ownDef)) return ownDef.Outputs.Keys.First();
        return "out";
    }

    public static PatinaNodeDecl GetDecl(string type, IReadOnlyDictionary<string, PatinaOwnNodeDef>? own = null)
    {
        if (Decls.TryGetValue(type, out var decl))
        {
            return decl;
        }
        if (own is not null && own.TryGetValue(type, out var ownDef))
        {
            return new PatinaNodeDecl(
                ownDef.Name,
                version: 1,
                ownDef.Outputs.Keys.First(),
                ownDef.Inputs,
                new Dictionary<string, string>(StringComparer.Ordinal),
                ownDef.Outputs,
                [
                    new PatinaParamDecl("numbers", "Numbers", null, null, null),
                    new PatinaParamDecl("seed", "Seed", 0.0, 4294967295.0, null),
                ]);
        }
        throw new PatinaIrException($"Unknown/unsupported Patina node type '{type}'.");
    }

    public static bool AcceptsType(string constraint, PatinaFieldType actual)
    {
        return constraint switch
        {
            "Gray" => actual == PatinaFieldType.Gray,
            "Color" => actual == PatinaFieldType.Color,
            "Vec2" => actual == PatinaFieldType.Vec2,
            "Vec3" => actual == PatinaFieldType.Vec3,
            "Id" => actual == PatinaFieldType.Id,
            "GrayOrColor" => actual is PatinaFieldType.Gray or PatinaFieldType.Color,
            "Numeric" => actual is PatinaFieldType.Gray or PatinaFieldType.Color or PatinaFieldType.Vec2 or PatinaFieldType.Vec3,
            "GrayOrId" => actual is PatinaFieldType.Gray or PatinaFieldType.Id,
            "Any" => true,
            _ => false,
        };
    }

    public static PatinaFieldType ResolveOutputType(
        string spec,
        IReadOnlyDictionary<string, PatinaFieldType> resolvedInputs,
        string nodeId,
        string nodeType)
    {
        if (spec.StartsWith("Like(", StringComparison.Ordinal) && spec.EndsWith(')'))
        {
            var inner = spec[5..^1];
            var inputNames = inner.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var types = new List<PatinaFieldType>();
            foreach (var name in inputNames)
            {
                if (resolvedInputs.TryGetValue(name, out var ft))
                {
                    types.Add(ft);
                }
            }
            if (types.Count == 0)
            {
                throw new PatinaIrException($"Node '{nodeId}' (type '{nodeType}'): cannot resolve '{spec}' with no bound inputs.");
            }
            var nonGray = types.Where(t => t != PatinaFieldType.Gray).Distinct().ToList();
            if (nonGray.Count == 0)
            {
                return PatinaFieldType.Gray;
            }
            if (nonGray.Count == 1)
            {
                return nonGray[0];
            }
            throw new PatinaIrException(
                $"Node '{nodeId}' (type '{nodeType}'): cannot combine incompatible types {string.Join(", ", nonGray)}.");
        }

        return spec switch
        {
            "Gray" => PatinaFieldType.Gray,
            "Color" => PatinaFieldType.Color,
            "Vec2" => PatinaFieldType.Vec2,
            "Vec3" => PatinaFieldType.Vec3,
            "Id" => PatinaFieldType.Id,
            _ => throw new PatinaIrException($"Node '{nodeId}' (type '{nodeType}'): invalid output type spec '{spec}'."),
        };
    }

    private static Dictionary<string, PatinaNodeDecl> BuildCatalog()
    {
        var map = new Dictionary<string, PatinaNodeDecl>(StringComparer.Ordinal);

        void Reg(
            string name,
            int version,
            string defOut,
            (string, string)[] inputs,
            (string, string)[] optInputs,
            (string, string)[] outputs,
            PatinaParamDecl[] @params)
        {
            map[name] = new PatinaNodeDecl(
                name,
                version,
                defOut,
                inputs.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal),
                optInputs.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal),
                outputs.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal),
                @params);
        }

        PatinaParamDecl P(string name, string kind, double? min, double? max, string[]? choices) =>
            new(name, kind, min, max, choices);

        PatinaParamDecl PR(string name, string kind, double? min, double? max, string[]? choices) =>
            new(name, kind, min, max, choices, IsRequired: true);

        // Full Patina v1.1.0 node catalog
        Reg("abs", 1, "out", [("x", "Numeric")], [], [("out", "Like(x)")], []);
        Reg("add", 1, "out", [("a", "Numeric"), ("b", "Numeric")], [], [("out", "Like(a, b)")], []);
        Reg("aggregate", 1, "height", [], [("gone", "Gray"), ("expose", "Gray")], [("height", "Gray"), ("id", "Id"), ("stone", "Gray"), ("hole", "Gray")], [P("size", "Length", 0.001, 0.2, null), P("smallest", "Length", 0.0005, 0.1, null), P("amount", "Float", 0.0, 1.0, null), P("large", "Float", 0.0, 1.0, null), P("proud", "Float", 0.0, 1.0, null), P("angular", "Float", 0.0, 1.0, null), P("rough", "Float", 0.0, 1.0, null), P("depth", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("aniso_noise", 1, "out", [], [], [("out", "Gray")], [P("scale", "IntVec2Param", 1.0, 1024.0, null), P("octaves", "Int", 1.0, 6.0, null), P("gain", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("ao", 2, "out", [("height", "Gray")], [], [("out", "Gray")], [P("relief", "Float", 0.0, 0.5, null), P("radius", "Length", 0.005, 0.25, null), P("aspect", "Float", 0.01, 100.0, null)]);
        Reg("ashlar", 3, "height", [], [], [("height", "Gray"), ("id", "Id"), ("edge", "Gray"), ("uv", "Vec2"), ("parity", "Gray")], [P("count", "IntVec2Param", 1.0, 64.0, null), P("course_var", "Float", 0.0, 0.8, null), P("length_var", "Float", 0.0, 0.9, null), P("row_offset", "Float", -0.5, 0.5, null), P("gap", "Length", 0.0, 0.05, null), P("bevel", "Length", 0.0, 0.1, null), P("height_var", "Float", 0.0, 1.0, null), P("size_var", "Float", 0.0, 0.5, null), P("corner", "Length", 0.0, 0.1, null), P("wear", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("atlas_fill", 1, "out", [("x", "Numeric")], [], [("out", "Like(x)")], []);
        Reg("atlas_normal", 1, "out", [("height", "Gray"), ("frame_t", "Vec3"), ("frame_b", "Vec3"), ("normal_ws", "Vec3")], [], [("out", "Vec3")], []);
        Reg("auto_levels", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("low", "Float", 0.0, 0.5, null), P("high", "Float", 0.5, 1.0, null)]);
        Reg("bevel", 1, "out", [("mask", "Gray")], [], [("out", "Gray")], [P("width", "Length", 0.0, 0.25, null), P("profile", "Enum", null, null, new[] { "linear", "smooth", "round" })]);
        Reg("blend", 1, "out", [("base", "GrayOrColor"), ("top", "GrayOrColor")], [("mask", "Gray")], [("out", "Like(base, top)")], [P("mode", "Enum", null, null, new[] { "normal", "add", "subtract", "multiply", "screen", "overlay", "soft_light", "min", "max", "difference" }), P("opacity", "Float", 0.0, 1.0, null)]);
        Reg("blur", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("sigma", "Length", 0.0, 0.25, null)]);
        Reg("brick_faces", 1, "height", [("id", "Id")], [], [("height", "Gray"), ("id", "Id"), ("tone", "Gray"), ("holes", "Gray"), ("edge", "Gray"), ("piece", "Id"), ("chip", "Gray")], [P("size", "Length", 0.005, 0.5, null), P("proud", "Float", 0.0, 1.0, null), P("uneven", "Float", 0.0, 1.0, null), P("chips", "Float", 0.0, 1.0, null), P("spalled", "Float", 0.0, 1.0, null), P("cracks", "Float", 0.0, 1.0, null), P("rough", "Float", 0.0, 1.0, null), P("worn", "Float", 0.0, 1.0, null), P("joint", "Length", 0.0, 0.1, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("bricks", 1, "height", [], [("id", "Id")], [("height", "Gray"), ("id", "Id"), ("piece", "Id"), ("brick", "Gray"), ("tone", "Gray"), ("core", "Gray"), ("band", "Gray"), ("spots", "Gray"), ("holes", "Gray"), ("chip", "Gray"), ("film", "Gray"), ("mottle", "Gray"), ("speck", "Gray")], [P("count", "IntVec2Param", 1.0, 64.0, null), P("bond", "Enum", null, null, new[] { "running", "third", "flemish", "english", "stack", "common", "wild" }), P("size", "Length", 0.005, 0.5, null), P("joint", "Length", 0.0, 0.1, null), P("variety", "Float", 0.0, 1.0, null), P("chips", "Float", 0.0, 1.0, null), P("torn", "Float", 0.0, 1.0, null), P("creased", "Float", 0.0, 1.0, null), P("pits", "Float", 0.0, 1.0, null), P("spots", "Float", 0.0, 1.0, null), P("spalled", "Float", 0.0, 1.0, null), P("worn", "Float", 0.0, 1.0, null), P("recess", "Float", -0.5, 2.0, null), P("hollow", "Float", 0.0, 1.0, null), P("smear", "Float", 0.0, 1.0, null), P("aged", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("broken_plates", 1, "height", [], [], [("height", "Gray"), ("id", "Id"), ("lip", "Gray"), ("scar", "Gray"), ("gap", "Gray")], [P("size", "Length", 0.01, 0.35, null), P("smallest", "Length", 0.002, 0.35, null), P("stretch", "Float", 1.0, 6.0, null), P("angle", "Float", 0.0, 360.0, null), P("stray", "Float", 0.0, 1.0, null), P("tilt", "Float", 0.0, 1.0, null), P("amount", "Float", 0.0, 1.0, null), P("small", "Float", 0.0, 1.0, null), P("patchy", "Float", 0.0, 1.0, null), P("ragged", "Float", 0.0, 1.0, null), P("worn", "Float", 0.0, 1.0, null), P("scars", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("by_place", 1, "value", [], [], [("value", "Gray"), ("color", "Color")], [PR("values", "GridText", null, null, null), P("kind", "Enum", null, null, new[] { "value", "brightness" }), P("soft", "Float", 0.0, 1.0, null), P("ragged", "Float", 0.0, 2.0, null), P("wrap", "Enum", null, null, new[] { "none", "x", "y", "both" }), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("cast_concrete", 1, "height", [], [("density", "Gray"), ("broken", "Gray")], [("height", "Gray"), ("tone", "Gray"), ("holes", "Gray"), ("ties", "Gray"), ("drips", "Gray"), ("sand", "Gray")], [P("size", "Length", 0.001, 0.1, null), P("holes", "Float", 0.0, 1.0, null), P("patchy", "Float", 0.0, 1.0, null), P("tie_size", "Length", 0.0, 0.1, null), P("ties", "Positions", 0.0, 1.0, null), P("repeat", "IntVec2Param", 1.0, 8.0, null), P("joints", "Int", 0.0, 8.0, null), P("joint_at", "Float", 0.0, 1.0, null), P("crumbled", "Float", 0.0, 1.0, null), P("sandy", "Float", 0.0, 1.0, null), P("rough", "Float", 0.0, 1.0, null), P("uneven", "Float", 0.0, 1.0, null), P("cloudy", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("cavity", 1, "out", [("height", "Gray")], [], [("out", "Gray")], [P("radius", "Length", 0.002, 0.1, null), P("strength", "Float", 0.0, 100.0, null)]);
        Reg("clamp", 1, "out", [("x", "Numeric")], [], [("out", "Like(x)")], [P("lo", "Float", -10.0, 10.0, null), P("hi", "Float", -10.0, 10.0, null)]);
        Reg("colonies", 3, "mask", [], [("density", "Gray")], [("mask", "Gray"), ("interior", "Gray"), ("rim", "Gray"), ("height", "Gray"), ("id", "Id"), ("random", "Gray"), ("radial", "Gray")], [P("size", "Length", 0.005, 0.25, null), P("levels", "Int", 1.0, 4.0, null), P("amount", "Float", 0.0, 1.0, null), P("lobes", "Float", 0.0, 1.0, null), P("edge", "Float", 0.0, 1.0, null), P("follow", "Float", 0.0, 1.0, null), P("rim_width", "Length", 0.0005, 0.05, null), P("grain", "Length", 0.001, 0.05, null), P("texture", "Enum", null, null, new[] { "granular", "cracked", "smooth", "tufted" }), P("seed", "Seed", 0.0, 4294967295.0, null), P("form", "Enum", null, null, new[] { "patch", "rosette", "cushion" }), P("porosity", "Float", 0.0, 1.0, null), P("stretch", "Int", 1.0, 8.0, null), P("direction", "Enum", null, null, new[] { "x", "y" }), P("cover", "Float", 0.0, 1.0, null), P("feather", "Float", 0.0, 1.0, null), P("rough", "Float", 0.0, 1.0, null)]);
        Reg("combine", 1, "out", [("r", "Gray"), ("g", "Gray"), ("b", "Gray")], [], [("out", "Color")], []);
        Reg("const_color", 1, "out", [], [], [("out", "Color")], [PR("value", "ColorParam", null, null, null)]);
        Reg("const_gray", 1, "out", [], [], [("out", "Gray")], [PR("value", "Float", -1000000000.0, 1000000000.0, null)]);
        Reg("crack_line", 3, "depth", [], [], [("depth", "Gray"), ("dist", "Gray"), ("along", "Gray"), ("id", "Id")], [P("start", "Vec2Param", -1.0, 2.0, null), P("end", "Vec2Param", -1.0, 2.0, null), P("count", "IntVec2Param", 1.0, 16.0, null), P("align", "Enum", null, null, new[] { "center", "edge" }), P("chance", "Float", 0.0, 1.0, null), P("jitter", "Float", 0.0, 1.0, null), P("width", "Length", 0.0005, 0.05, null), P("width_var", "Float", 0.0, 1.0, null), P("taper", "Float", 0.0, 1.0, null), P("wiggle", "Float", 0.0, 1.0, null), P("branches", "Int", 0.0, 12.0, null), P("branch_length", "Length", 0.0, 0.5, null), P("jagged", "Float", 0.0, 1.0, null), P("spall", "Float", 0.0, 1.0, null), P("sub_branches", "Int", 0.0, 4.0, null), P("seed", "Seed", 0.0, 4294967295.0, null), P("rough", "Float", 0.0, 1.0, null)]);
        Reg("crack_open", 1, "open", [("line", "Gray")], [("where", "Gray")], [("open", "Gray"), ("chip", "Gray"), ("gone", "Gray"), ("height", "Gray"), ("dist", "Gray")], [P("width", "Length", 0.0, 0.05, null), P("crumb", "Length", 0.0, 0.05, null), P("reach", "Length", 0.005, 0.5, null), P("web", "Float", 0.0, 1.0, null), P("crooked", "Float", 0.0, 1.0, null), P("rough", "Float", 0.0, 1.0, null), P("taper", "Length", 0.0, 0.3, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("curvature", 1, "signed", [("height", "Gray")], [], [("convex", "Gray"), ("concave", "Gray"), ("signed", "Gray")], [P("radius", "Length", 0.002, 0.1, null), P("strength", "Float", 0.0, 100.0, null)]);
        Reg("curve", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("points", "Points", 0.0, 1.0, null)]);
        Reg("debris", 1, "height", [], [("density", "Gray"), ("ground", "Gray")], [("height", "Gray"), ("id", "Id"), ("cover", "Gray"), ("uv", "Vec2"), ("grain", "Gray"), ("crack", "Gray"), ("end", "Gray"), ("large", "Gray"), ("tint", "Gray")], [P("size", "Length", 0.01, 0.4, null), P("smallest", "Length", 0.002, 0.4, null), P("wide", "Float", 0.01, 0.4, null), P("amount", "Float", 0.0, 2.0, null), P("small", "Float", 0.0, 1.0, null), P("split", "Float", 0.0, 1.0, null), P("chips", "Float", 0.0, 1.0, null), P("angle", "Float", 0.0, 360.0, null), P("stray", "Float", 0.0, 1.0, null), P("bend", "Float", 0.0, 1.0, null), P("torn", "Float", 0.0, 2.0, null), P("chipped", "Float", 0.0, 1.0, null), P("patchy", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("dilate", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("radius", "Length", 0.0, 0.1, null)]);
        Reg("directional_blur", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("angle", "Float", 0.0, 180.0, null), P("length", "Length", 0.0, 0.25, null)]);
        Reg("distance", 1, "out", [("mask", "Gray")], [], [("out", "Gray")], [P("target", "Enum", null, null, new[] { "on", "off" })]);
        Reg("div", 1, "out", [("a", "Numeric"), ("b", "Numeric")], [], [("out", "Like(a, b)")], []);
        Reg("edge_detect", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("width", "Length", 0.0, 0.1, null)]);
        Reg("erode", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("radius", "Length", 0.0, 0.1, null)]);
        Reg("fbm", 2, "out", [], [], [("out", "Gray")], [P("basis", "Enum", null, null, new[] { "perlin", "value", "worley" }), P("freq", "Int", 1.0, 256.0, null), P("octaves", "Int", 1.0, 10.0, null), P("gain", "Float", 0.0, 1.0, null), P("mode", "Enum", null, null, new[] { "fbm", "ridged", "billow", "turbulence" }), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("fbm3d", 1, "out", [("position", "Vec3")], [], [("out", "Gray")], [P("scale", "Float", 0.01, 1000.0, null), P("octaves", "Int", 1.0, 10.0, null), P("gain", "Float", 0.0, 1.0, null), P("mode", "Enum", null, null, new[] { "fbm", "ridged", "billow", "turbulence" }), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("fill_joints", 1, "height", [("height", "Gray"), ("id", "Id")], [], [("height", "Gray"), ("stone", "Gray"), ("tone", "Gray"), ("film", "Gray"), ("holes", "Gray"), ("fill", "Gray")], [P("size", "Length", 0.01, 0.4, null), P("fill", "Float", 0.0, 1.0, null), P("smear", "Float", 0.0, 1.0, null), P("shrunk", "Float", 0.0, 1.0, null), P("sandy", "Float", 0.0, 1.0, null), P("grain", "Length", 0.0005, 0.02, null), P("cracks", "Float", 0.0, 1.0, null), P("film", "Float", 0.0, 1.0, null), P("sag", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("fine_detail", 5, "tone", [], [("id", "Id")], [("tone", "Gray"), ("tint", "Gray"), ("height", "Gray"), ("specks", "Gray"), ("pits", "Gray"), ("cracks", "Gray"), ("bumps", "Gray")], [P("size", "Length", 0.002, 0.5, null), P("specks", "Float", 0.0, 1.0, null), P("pits", "Float", 0.0, 1.0, null), P("cracks", "Float", 0.0, 1.0, null), P("bumps", "Float", 0.0, 1.0, null), P("patchy", "Float", 0.0, 1.0, null), P("vary", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("folded", 1, "height", [], [], [("height", "Gray"), ("crease", "Gray")], [P("count", "IntVec2Param", 1.0, 16.0, null), P("fold", "Float", 0.0, 1.0, null), P("rumple", "Float", 0.0, 1.0, null), P("crumple", "Float", 0.0, 1.0, null), P("stiff", "Float", 0.0, 1.0, null), P("uneven", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("fract", 1, "out", [("x", "Numeric")], [], [("out", "Like(x)")], []);
        Reg("fractures", 4, "depth", [], [("mask", "Gray")], [("depth", "Gray"), ("dist", "Gray"), ("id", "Id"), ("crack_id", "Id"), ("uv", "Vec2")], [P("mode", "Enum", null, null, new[] { "network", "lines" }), P("scale", "Int", 1.0, 32.0, null), P("count", "Int", 1.0, 8.0, null), P("angle", "Float", -180.0, 180.0, null), P("angle_spread", "Float", 0.0, 180.0, null), P("strands", "Int", 1.0, 3.0, null), P("width", "Length", 0.0005, 0.05, null), P("width_var", "Float", 0.0, 1.0, null), P("wiggle", "Float", 0.0, 1.0, null), P("branches", "Float", 0.0, 1.0, null), P("detail", "Int", 2.0, 64.0, null), P("branch_width", "Float", 0.0, 1.0, null), P("reach", "Length", 0.0, 0.5, null), P("seed", "Seed", 0.0, 4294967295.0, null), P("rough", "Float", 0.0, 1.0, null)]);
        Reg("gradient", 1, "out", [], [], [("out", "Gray")], [P("mode", "Enum", null, null, new[] { "linear", "radial" }), P("freq", "IntVec2Param", -16.0, 16.0, null), P("phase", "Float", 0.0, 1.0, null), P("center", "Vec2Param", 0.0, 1.0, null), P("radius", "Length", 0.01, 0.55, null)]);
        Reg("grayscale", 1, "out", [("x", "Color")], [], [("out", "Gray")], []);
        Reg("hex", 4, "height", [], [], [("height", "Gray"), ("id", "Id"), ("edge", "Gray"), ("uv", "Vec2"), ("parity", "Gray")], [P("count", "IntVec2Param", 1.0, 64.0, null), P("gap", "Length", 0.0, 0.05, null), P("bevel", "Length", 0.0, 0.1, null), P("height_var", "Float", 0.0, 1.0, null), P("wear", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("histogram_scan", 1, "out", [("x", "Gray")], [], [("out", "Gray")], [P("position", "Float", 0.0, 1.0, null), P("contrast", "Float", 0.0, 1.0, null)]);
        Reg("hsv", 1, "out", [("x", "Color")], [], [("out", "Color")], [P("hue", "Float", -0.5, 0.5, null), P("saturation", "Float", 0.0, 4.0, null), P("value", "Float", 0.0, 4.0, null)]);
        Reg("interference", 1, "out", [], [], [("out", "Gray")], [P("mode", "Enum", null, null, new[] { "radial", "planar" }), P("sources", "Int", 1.0, 16.0, null), P("freq", "Float", 1.0, 64.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("invert", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], []);
        Reg("layout", 1, "height", [], [], [("height", "Gray"), ("mask", "Gray"), ("id", "Id"), ("edge", "Gray"), ("dots", "Gray"), ("uv", "Vec2"), ("color", "Color")], [PR("parts", "Parts", null, null, null), P("units", "Float", 1.0, 16384.0, null), P("wrap", "Enum", null, null, new[] { "none", "x", "y", "both" }), P("edge", "Float", 0.0, 64.0, null), P("rim", "Length", 0.0, 0.1, null)]);
        Reg("levels", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("in_lo", "Float", -1000.0, 1000.0, null), P("in_hi", "Float", -1000.0, 1000.0, null), P("gamma", "Float", 0.1, 10.0, null), P("out_lo", "Float", 0.0, 1.0, null), P("out_hi", "Float", 0.0, 1.0, null)]);
        Reg("masonry", 8, "height", [], [("id", "Id"), ("back", "Gray")], [("height", "Gray"), ("id", "Id"), ("gap", "Gray"), ("damage", "Gray"), ("film", "Gray"), ("tone", "Gray"), ("uv", "Vec2"), ("units", "Gray"), ("mortar", "Gray"), ("pits", "Gray")], [P("count", "IntVec2Param", 1.0, 64.0, null), P("style", "Enum", null, null, new[] { "coursed", "rubble" }), P("wear", "Float", 0.0, 1.0, null), P("mortar", "Float", 0.0, 1.0, null), P("uneven", "Float", 0.0, 1.0, null), P("gap", "Length", 0.0, 0.05, null), P("rounding", "Length", 0.0, 0.05, null), P("course_var", "Float", 0.0, 0.8, null), P("length_var", "Float", 0.0, 0.9, null), P("row_offset", "Float", -0.5, 0.5, null), P("height_var", "Float", 0.0, 1.0, null), P("align", "Enum", null, null, new[] { "center", "edge" }), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("max", 1, "out", [("a", "Numeric"), ("b", "Numeric")], [], [("out", "Like(a, b)")], []);
        Reg("min", 1, "out", [("a", "Numeric"), ("b", "Numeric")], [], [("out", "Like(a, b)")], []);
        Reg("mirror", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("axis", "Enum", null, null, new[] { "x", "y", "both" }), P("mode", "Enum", null, null, new[] { "half", "flip" }), P("other_half", "Bool", null, null, null)]);
        Reg("mix", 1, "out", [("a", "GrayOrColor"), ("b", "GrayOrColor"), ("t", "Gray")], [], [("out", "Like(a, b)")], []);
        Reg("mix_id", 1, "id", [("a", "Id"), ("b", "Id"), ("t", "Gray")], [], [("id", "Id")], []);
        Reg("mod", 1, "out", [("x", "Numeric")], [], [("out", "Like(x)")], [P("by", "Float", 0.001, 100.0, null)]);
        Reg("mul", 1, "out", [("a", "Numeric"), ("b", "Numeric")], [], [("out", "Like(a, b)")], []);
        Reg("neg", 1, "out", [("a", "Numeric")], [], [("out", "Like(a)")], []);
        Reg("normal_from_height", 2, "out", [("height", "Gray")], [], [("out", "Color")], [P("relief", "Float", 0.0, 0.5, null), P("convention", "Enum", null, null, new[] { "gl", "dx" }), P("aspect", "Float", 0.01, 100.0, null)]);
        Reg("offset", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("shift", "Vec2Param", -1.0, 1.0, null)]);
        Reg("palette", 1, "color", [], [("id", "Id")], [("color", "Color"), ("pick", "Id")], [PR("colors", "ColorStops", 0.0, 1.0, null), P("size", "Length", 0.002, 1.0, null), P("detail", "Float", 0.0, 1.0, null), P("grain", "Length", 0.0, 0.05, null), P("speckle", "Float", 0.0, 1.0, null), P("blend", "Float", 0.0, 1.0, null), P("pieces", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("peel_off", 1, "gone", [], [("height", "Gray"), ("id", "Id"), ("density", "Gray")], [("gone", "Gray"), ("edge", "Gray"), ("height", "Gray"), ("piece", "Id")], [P("amount", "Float", 0.0, 1.0, null), P("size", "Length", 0.004, 0.5, null), P("rough", "Float", 0.0, 1.0, null), P("edges", "Float", 0.0, 2.0, null), P("curl", "Float", 0.0, 1.0, null), P("stretch", "Float", 1.0, 12.0, null), P("direction", "Enum", null, null, new[] { "x", "y" }), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("perlin", 2, "out", [], [], [("out", "Gray")], [P("freq", "Int", 1.0, 256.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("pick_cells", 1, "mask", [("id", "Id")], [], [("mask", "Gray")], [P("columns", "Int", 1.0, 128.0, null), P("rows", "Int", 1.0, 128.0, null), P("cells", "Cells", 0.0, 127.0, null), P("count", "Int", 0.0, 4096.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("pile", 1, "height", [], [], [("height", "Gray"), ("id", "Id"), ("tone", "Gray"), ("gap", "Gray")], [P("count", "Int", 2.0, 1024.0, null), P("kind", "Enum", null, null, new[] { "cut", "loop" }), P("lean", "Float", 0.0, 1.0, null), P("angle", "Float", 0.0, 360.0, null), P("stray", "Float", 0.0, 1.0, null), P("clump", "Float", 0.0, 1.0, null), P("splay", "Float", 0.0, 1.0, null), P("fibres", "Int", 2.0, 64.0, null), P("twist", "Float", 0.0, 1.0, null), P("uneven", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("planks", 3, "height", [], [], [("height", "Gray"), ("id", "Id"), ("edge", "Gray"), ("gap", "Gray"), ("uv", "Vec2"), ("parity", "Gray")], [P("count", "IntVec2Param", 1.0, 64.0, null), P("length_var", "Float", 0.0, 0.9, null), P("gap", "Length", 0.0, 0.05, null), P("bevel", "Length", 0.0, 0.1, null), P("height_var", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null), P("direction", "Enum", null, null, new[] { "x", "y" }), P("width_var", "Float", 0.0, 0.8, null), P("stagger", "Float", 0.0, 1.0, null), P("joints", "Bool", null, null, null), P("wear", "Float", 0.0, 1.0, null)]);
        Reg("plants", 2, "height", [], [("density", "Gray")], [("height", "Gray"), ("leaf", "Gray"), ("stem", "Gray"), ("id", "Id"), ("plant", "Id"), ("uv", "Vec2"), ("tip", "Gray"), ("dry", "Gray")], [P("habit", "Enum", null, null, new[] { "grass", "creeper", "rosette", "litter" }), P("count", "Int", 1.0, 20000.0, null), P("size", "Length", 0.005, 0.2, null), P("scale", "Vec2Param", 0.05, 1.0, null), P("leaf", "Length", 0.0005, 0.1, null), P("fullness", "Float", 0.0, 1.0, null), P("upright", "Float", 0.0, 1.0, null), P("dead", "Float", 0.0, 1.0, null), P("leaves", "Float", 0.0, 1.0, null), P("lean", "Float", 0.0, 1.0, null), P("angle", "Float", 0.0, 360.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("points", 2, "height", [], [], [("height", "Gray"), ("id", "Id"), ("uv", "Vec2")], [P("positions", "Positions", 0.0, 1.0, null), P("shape", "Enum", null, null, new[] { "disc", "square", "line", "star", "leaf", "pebble", "chip", "footprint", "tuft" }), P("size", "Length", 0.001, 0.2, null), P("scale", "Vec2Param", 0.0, 1.0, null), P("aspect", "Float", 0.02, 1.0, null), P("angle", "Float", -180.0, 180.0, null), P("angle_spread", "Float", 0.0, 360.0, null), P("value", "Vec2Param", 0.0, 1.0, null), P("profile", "Enum", null, null, new[] { "flat", "dome", "cone" }), P("softness", "Float", 0.0, 1.0, null), P("jitter", "Length", 0.0, 0.1, null), P("combine", "Enum", null, null, new[] { "max", "add" }), P("seed", "Seed", 0.0, 4294967295.0, null), P("repeat", "IntVec2Param", 1.0, 64.0, null), P("outline", "Enum", null, null, new[] { "auto", "clean", "natural" }), P("rough", "Float", 0.0, 1.0, null)]);
        Reg("posterize", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("steps", "Int", 2.0, 256.0, null)]);
        Reg("pow", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("exponent", "Float", 0.0, 8.0, null)]);
        Reg("ramp", 1, "out", [("x", "Gray")], [], [("out", "Color")], [PR("stops", "ColorStops", 0.0, 1.0, null), P("interpolation", "Enum", null, null, new[] { "linear", "smooth", "constant" })]);
        Reg("recess", 5, "depth", [], [], [("depth", "Gray"), ("mask", "Gray"), ("surround", "Gray"), ("sill", "Gray"), ("block", "Id"), ("id", "Id"), ("uv", "Vec2")], [P("positions", "Positions", 0.0, 1.0, null), P("size", "Vec2Param", 0.0, 1.0, null), P("shape", "Enum", null, null, new[] { "rect", "arch", "round" }), P("rise", "Float", 0.0, 1.0, null), P("repeat", "IntVec2Param", 1.0, 32.0, null), P("uneven", "Float", 0.0, 1.0, null), P("reveal", "Length", 0.0, 0.1, null), P("surround", "Length", 0.0, 0.2, null), P("sill", "Length", 0.0, 0.1, null), P("stones", "Length", 0.0, 0.3, null), P("wear", "Float", 0.0, 1.0, null), P("raised", "Bool", null, null, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("remap", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("from_lo", "Float", -10.0, 10.0, null), P("from_hi", "Float", -10.0, 10.0, null), P("to_lo", "Float", -10.0, 10.0, null), P("to_hi", "Float", -10.0, 10.0, null), P("clamp", "Bool", null, null, null)]);
        Reg("repeat", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("count", "Int", 1.0, 16.0, null)]);
        Reg("rings", 1, "out", [], [], [("out", "Gray")], [P("shape", "Enum", null, null, new[] { "sine", "triangle", "saw", "square" }), P("freq", "Float", 0.5, 64.0, null), P("center", "Vec2Param", 0.0, 1.0, null), P("phase", "Float", 0.0, 1.0, null), P("softness", "Float", 0.0, 0.5, null)]);
        Reg("rocks", 3, "height", [], [("density", "Gray")], [("height", "Gray"), ("id", "Id"), ("face", "Id"), ("ground", "Gray"), ("large", "Gray"), ("uv", "Vec2")], [P("size", "Length", 0.004, 0.2, null), P("smallest", "Length", 0.0015, 0.1, null), P("large", "Float", 0.0, 1.0, null), P("amount", "Float", 0.0, 1.0, null), P("patchy", "Float", 0.0, 1.0, null), P("chunky", "Float", 0.0, 1.0, null), P("rough", "Float", 0.0, 1.0, null), P("rounding", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("rotate90", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("turns", "Int", 0.0, 3.0, null)]);
        Reg("rub_off", 1, "coat", [("height", "Gray")], [("area", "Gray"), ("hole", "Gray"), ("id", "Id"), ("density", "Gray")], [("coat", "Gray"), ("thin", "Gray"), ("height", "Gray")], [P("amount", "Float", 0.0, 1.0, null), P("size", "Length", 0.0005, 0.1, null), P("patch", "Length", 0.005, 1.0, null), P("tops", "Float", 0.0, 2.0, null), P("patchy", "Float", 0.0, 2.0, null), P("edge", "Length", 0.0, 0.1, null), P("thick", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("scatter", 3, "height", [], [("stamp", "Gray"), ("density", "Gray"), ("value_from", "Gray")], [("height", "Gray"), ("id", "Id"), ("uv", "Vec2")], [P("count", "Int", 1.0, 20000.0, null), P("evenness", "Float", 0.0, 1.0, null), P("shape", "Enum", null, null, new[] { "disc", "square", "line", "star", "leaf", "pebble", "chip", "footprint", "tuft" }), P("size", "Length", 0.001, 0.2, null), P("scale", "Vec2Param", 0.0, 1.0, null), P("aspect", "Float", 0.02, 1.0, null), P("angle", "Float", -180.0, 180.0, null), P("angle_spread", "Float", 0.0, 360.0, null), P("value", "Vec2Param", 0.0, 1.0, null), P("profile", "Enum", null, null, new[] { "flat", "dome", "cone" }), P("softness", "Float", 0.0, 1.0, null), P("combine", "Enum", null, null, new[] { "max", "add" }), P("stamp_grid", "Int", 1.0, 4.0, null), P("seed", "Seed", 0.0, 4294967295.0, null), P("outline", "Enum", null, null, new[] { "auto", "clean", "natural" }), P("rough", "Float", 0.0, 1.0, null)]);
        Reg("scratches", 3, "out", [], [("density", "Gray")], [("out", "Gray")], [P("count", "Int", 1.0, 5000.0, null), P("bundle_size", "Int", 1.0, 64.0, null), P("bundle_width", "Length", 0.0, 0.2, null), P("fan", "Float", 0.0, 45.0, null), P("length", "Vec2Param", 0.0, 0.5, null), P("width", "Length", 0.0005, 0.1, null), P("width_var", "Float", 0.0, 1.0, null), P("angle", "Float", -180.0, 180.0, null), P("angle_spread", "Float", 0.0, 360.0, null), P("depth", "Vec2Param", 0.0, 1.0, null), P("taper", "Float", 0.0, 1.0, null), P("curve", "Float", 0.0, 1.0, null), P("breakup", "Float", 0.0, 1.0, null), P("profile", "Enum", null, null, new[] { "v", "round" }), P("rough", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("scratches3d", 1, "out", [("position", "Vec3"), ("normal", "Vec3")], [], [("out", "Gray"), ("id", "Gray")], [P("density", "Float", 0.0, 20000.0, null), P("length", "Vec2Param", 0.001, 2.0, null), P("width", "Float", 5e-05, 0.05, null), P("depth", "Vec2Param", 0.0, 1.0, null), P("direction", "Vec3Param", -1.0, 1.0, null), P("spread", "Float", 0.0, 180.0, null), P("bundle_size", "Int", 1.0, 32.0, null), P("bundle_width", "Float", 0.0, 0.1, null), P("fan", "Float", 0.0, 45.0, null), P("breakup", "Float", 0.0, 1.0, null), P("taper", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("seep", 1, "out", [("source", "Gray")], [("length_by", "Gray")], [("out", "Gray"), ("mask", "Gray"), ("front", "Gray"), ("height", "Gray")], [P("angle", "Float", -180.0, 180.0, null), P("length", "Length", 0.0, 0.5, null), P("fingers", "Float", 0.0, 1.0, null), P("finger_width", "Length", 0.002, 0.1, null), P("edge", "Float", 0.0, 1.0, null), P("falloff", "Float", 0.0, 4.0, null), P("front_width", "Length", 0.0005, 0.05, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("sewn_seam", 1, "height", [], [], [("height", "Gray"), ("thread", "Gray"), ("band", "Gray"), ("line", "Gray"), ("id", "Id")], [P("count", "Int", 1.0, 32.0, null), P("at", "Float", 0.0, 1.0, null), P("direction", "Enum", null, null, new[] { "across", "down" }), P("kind", "Enum", null, null, new[] { "lap", "felled", "piping", "butt" }), P("width", "Length", 0.001, 0.2, null), P("rows", "Int", 0.0, 4.0, null), P("stitch", "Length", 0.001, 0.2, null), P("thread", "Length", 0.0002, 0.05, null), P("pucker", "Float", 0.0, 1.0, null), P("rough", "Float", 0.0, 1.0, null), P("worn", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("shape", 1, "mask", [], [], [("mask", "Gray"), ("sdf", "Gray")], [P("shape", "Enum", null, null, new[] { "disc", "rectangle", "rounded_rect", "polygon", "star", "ellipse", "lozenge" }), P("size", "Vec2Param", 0.0, 1.0, null), P("sides", "Int", 3.0, 12.0, null), P("star_depth", "Float", 0.0, 1.0, null), P("roundness", "Float", 0.0, 1.0, null), P("rotation", "Float", -180.0, 180.0, null), P("center", "Vec2Param", 0.0, 1.0, null), P("softness", "Length", 0.0, 0.1, null)]);
        Reg("sharpen", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("amount", "Float", 0.0, 10.0, null), P("radius", "Length", 0.0, 0.02, null), P("clamp", "Bool", null, null, null)]);
        Reg("shrink", 1, "out", [("x", "Numeric")], [], [("out", "Like(x)")], [P("factor", "Int", 1.0, 8.0, null)]);
        Reg("shrink_id", 1, "out", [("x", "Id")], [], [("out", "Id")], [P("factor", "Int", 1.0, 8.0, null)]);
        Reg("shrink_normal", 1, "out", [("x", "Vec3")], [], [("out", "Vec3")], [P("factor", "Int", 1.0, 8.0, null)]);
        Reg("shrink_surface", 1, "albedo", [("albedo", "Color"), ("opacity", "Gray"), ("normal", "Vec3"), ("roughness", "Gray"), ("metallic", "Gray")], [], [("albedo", "Color"), ("opacity", "Gray"), ("normal", "Vec3"), ("roughness", "Gray"), ("metallic", "Gray")], [P("factor", "Int", 1.0, 8.0, null)]);
        Reg("sin", 1, "out", [("x", "Numeric")], [], [("out", "Like(x)")], []);
        Reg("slope_blur", 1, "out", [("x", "GrayOrColor"), ("slope", "Gray")], [], [("out", "Like(x)")], [P("intensity", "Length", -0.1, 0.1, null), P("samples", "Int", 1.0, 32.0, null), P("mode", "Enum", null, null, new[] { "average", "min", "max" })]);
        Reg("smear", 1, "out", [("x", "GrayOrColor")], [("length_by", "Gray")], [("out", "Like(x)")], [P("angle", "Float", -180.0, 180.0, null), P("length", "Length", 0.0, 0.5, null), P("falloff", "Float", 0.0, 4.0, null), P("mode", "Enum", null, null, new[] { "max", "average" }), P("length_at", "Enum", null, null, new[] { "tail", "mark" })]);
        Reg("smoothstep", 2, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("lo", "Float", -1000.0, 1000.0, null), P("hi", "Float", -1000.0, 1000.0, null)]);
        Reg("split", 1, "r", [("x", "Color")], [], [("r", "Gray"), ("g", "Gray"), ("b", "Gray")], []);
        Reg("split_vec2", 1, "x", [("v", "Vec2")], [], [("x", "Gray"), ("y", "Gray")], []);
        Reg("split_vec3", 1, "x", [("v", "Vec3")], [], [("x", "Gray"), ("y", "Gray"), ("z", "Gray")], []);
        Reg("stack_decode_normal", 1, "out", [("enc", "Color")], [], [("out", "Vec3")], []);
        Reg("stack_detail_normal", 1, "out", [("height", "Gray"), ("detail", "Vec2")], [], [("out", "Vec3")], [P("relief", "Float", 0.0, 0.5, null), P("aspect", "Float", 0.01, 100.0, null)]);
        Reg("stack_height", 3, "height", [("below", "Gray")], [("mask", "Gray"), ("profile", "Gray"), ("guide", "Gray")], [("height", "Gray"), ("alpha", "Gray"), ("mask", "Gray")], [P("mode", "Enum", null, null, new[] { "add", "subtract", "height_max", "height_min", "height_blend", "replace", "keep" }), P("amount", "Float", 0.0, 100.0, null), P("level", "Float", -100.0, 100.0, null), P("scale", "Float", -100.0, 100.0, null), P("range", "Float", 0.0, 100.0, null), P("softness", "Float", 0.0, 100.0, null), P("opacity", "Float", 0.0, 1.0, null), P("fillet", "Float", 0.0, 100.0, null)]);
        Reg("stack_hnorm", 1, "out", [("h", "Gray")], [], [("out", "Gray"), ("range", "Vec2")], []);
        Reg("stack_hrange", 1, "out", [("h", "Gray")], [], [("out", "Gray")], [P("lo", "Float", -10000.0, 10000.0, null), P("hi", "Float", -10000.0, 10000.0, null)]);
        Reg("stack_mix", 1, "out", [("below", "GrayOrColor"), ("top", "GrayOrColor"), ("alpha", "Gray")], [], [("out", "Like(below, top)")], [P("weight", "Float", 0.0, 1.0, null), P("mode", "Enum", null, null, new[] { "normal", "multiply" })]);
        Reg("stack_occlude", 1, "out", [("a", "Gray"), ("b", "Gray")], [], [("out", "Gray")], []);
        Reg("stack_settle", 1, "out", [("below", "Gray"), ("profile", "Gray"), ("guide", "Gray"), ("noise", "Gray")], [], [("out", "Gray")], [P("scale", "Float", -100.0, 100.0, null), P("share", "Float", 0.0, 1.0, null), P("find", "Bool", null, null, null), P("ragged", "Float", 0.0, 4.0, null)]);
        Reg("stack_stats", 1, "stats", [("mask", "Gray"), ("alpha", "Gray"), ("visible", "Gray")], [], [("stats", "Color")], []);
        Reg("stone_faces", 1, "height", [("id", "Id")], [("bedding", "Gray"), ("out", "Gray")], [("height", "Gray"), ("id", "Id"), ("tone", "Gray"), ("holes", "Gray"), ("edge", "Gray"), ("piece", "Id")], [P("size", "Length", 0.01, 0.4, null), P("proud", "Float", 0.0, 1.0, null), P("uneven", "Float", 0.0, 1.0, null), P("broken", "Float", 0.0, 1.0, null), P("rough", "Float", 0.0, 1.0, null), P("layered", "Float", 0.0, 1.0, null), P("pitted", "Float", 0.0, 1.0, null), P("ragged", "Float", 0.0, 2.0, null), P("worn", "Float", 0.0, 1.0, null), P("cracks", "Float", 0.0, 1.0, null), P("joint", "Length", 0.0, 0.1, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("sub", 1, "out", [("a", "Numeric"), ("b", "Numeric")], [], [("out", "Like(a, b)")], []);
        Reg("threshold", 1, "out", [("x", "GrayOrColor")], [], [("out", "Like(x)")], [P("level", "Float", -1000.0, 1000.0, null)]);
        Reg("tile_random", 2, "value", [("id", "GrayOrId")], [], [("value", "Gray"), ("color", "Color")], [P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("tiles", 4, "height", [], [], [("height", "Gray"), ("id", "Id"), ("edge", "Gray"), ("uv", "Vec2"), ("parity", "Gray")], [P("count", "IntVec2Param", 1.0, 64.0, null), P("row_offset", "Float", -0.5, 0.5, null), P("column_offset", "Float", -0.5, 0.5, null), P("gap", "Length", 0.0, 0.05, null), P("bevel", "Length", 0.0, 0.1, null), P("height_var", "Float", 0.0, 1.0, null), P("align", "Enum", null, null, new[] { "center", "edge" }), P("seed", "Seed", 0.0, 4294967295.0, null), P("row_jitter", "Float", 0.0, 1.0, null), P("size_var", "Float", 0.0, 0.5, null), P("corner", "Length", 0.0, 0.1, null), P("wear", "Float", 0.0, 1.0, null)]);
        Reg("trickle", 2, "out", [("source", "Gray")], [("length_by", "Gray")], [("out", "Gray"), ("halo", "Gray"), ("along", "Gray"), ("id", "Id")], [P("direction", "Enum", null, null, new[] { "down", "up", "right", "left" }), P("length", "Length", 0.005, 1.0, null), P("spacing", "Length", 0.001, 0.1, null), P("chance", "Float", 0.0, 1.0, null), P("width", "Length", 0.0005, 0.05, null), P("variation", "Float", 0.0, 1.0, null), P("meander", "Length", 0.0, 0.05, null), P("taper", "Float", 0.0, 1.0, null), P("fade_in", "Float", 0.0, 1.0, null), P("falloff", "Float", 0.0, 4.0, null), P("halo", "Float", 1.0, 12.0, null), P("start", "Enum", null, null, new[] { "edge", "along" }), P("rough", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("triplanar_sample", 1, "out", [("tile", "GrayOrColor"), ("position", "Vec3"), ("normal", "Vec3")], [], [("out", "Like(tile)")], [P("scale", "Float", 0.001, 100.0, null), P("sharpness", "Float", 1.0, 64.0, null)]);
        Reg("tufted", 2, "height", [], [], [("height", "Gray"), ("button", "Gray"), ("cord", "Gray"), ("line", "Gray"), ("rub", "Gray"), ("pull", "Vec2")], [P("count", "IntVec2Param", 1.0, 32.0, null), P("pattern", "Enum", null, null, new[] { "diamond", "square" }), P("button", "Length", 0.0, 0.3, null), P("sunk", "Float", 0.0, 1.0, null), P("plump", "Float", 0.0, 1.0, null), P("pleat", "Float", 0.0, 1.0, null), P("cord", "Length", 0.0, 0.1, null), P("wrinkle", "Float", 0.0, 1.0, null), P("uneven", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("value_noise", 2, "out", [], [], [("out", "Gray")], [P("freq", "Int", 1.0, 512.0, null), P("interp", "Enum", null, null, new[] { "smooth", "linear", "quintic" }), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("vec2", 1, "out", [("x", "Gray"), ("y", "Gray")], [], [("out", "Vec2")], []);
        Reg("vec3", 1, "out", [("x", "Gray"), ("y", "Gray"), ("z", "Gray")], [], [("out", "Vec3")], []);
        Reg("warp", 1, "out", [("x", "GrayOrColor")], [("by", "Vec2"), ("by_slope", "Gray")], [("out", "Like(x)")], [P("amount", "Length", 0.0, 0.5, null), P("freq", "Int", 1.0, 64.0, null), P("octaves", "Int", 1.0, 6.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("water_stains", 1, "out", [], [("source", "Gray"), ("amount", "Gray"), ("surface", "Gray")], [("out", "Gray"), ("growth", "Gray"), ("wet", "Gray")], [P("length", "Length", 0.01, 2.0, null), P("strength", "Float", 0.0, 1.0, null), P("width", "Length", 0.002, 0.3, null), P("streaky", "Float", 0.0, 1.0, null), P("uneven", "Float", 0.0, 1.0, null), P("grain", "Float", 0.0, 1.0, null), P("speck", "Length", 0.001, 0.1, null), P("wander", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("waves", 1, "out", [], [], [("out", "Gray")], [P("shape", "Enum", null, null, new[] { "sine", "triangle", "saw", "square" }), P("freq", "IntVec2Param", -64.0, 64.0, null), P("phase", "Float", 0.0, 1.0, null), P("angle", "Float", -180.0, 180.0, null), P("cycles", "Int", 0.0, 64.0, null), P("softness", "Float", 0.0, 0.5, null)]);
        Reg("weather", 5, "grime", [("height", "Gray")], [("id", "Id")], [("grime", "Gray"), ("runs", "Gray"), ("worn", "Gray"), ("drift", "Gray")], [P("amount", "Float", 0.0, 1.0, null), P("wear", "Float", 0.0, 1.0, null), P("settle", "Float", 0.0, 2.0, null), P("scale", "Length", 0.002, 0.05, null), P("run_length", "Length", 0.01, 0.8, null), P("run_width", "Length", 0.001, 0.03, null), P("gravity", "Enum", null, null, new[] { "down", "none" }), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("weave", 4, "height", [], [], [("height", "Gray"), ("id", "Id"), ("across", "Gray"), ("tone", "Gray"), ("hairs", "Gray"), ("fray", "Gray")], [P("count", "Int", 2.0, 4096.0, null), P("rows", "Int", 0.0, 4096.0, null), P("pattern", "Enum", null, null, new[] { "plain", "twill", "herringbone", "basket", "satin" }), P("over", "Int", 2.0, 7.0, null), P("width", "Float", 0.1, 2.0, null), P("across_width", "Float", 0.0, 1.6, null), P("rough", "Float", 0.0, 1.0, null), P("twist", "Float", 0.0, 1.0, null), P("plies", "Int", 1.0, 4.0, null), P("fibres", "Int", 4.0, 64.0, null), P("hairs", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("weld_seam", 2, "height", [], [], [("height", "Gray"), ("bead", "Gray"), ("toe", "Gray"), ("halo", "Gray")], [P("start", "Vec2Param", -1.0, 2.0, null), P("end", "Vec2Param", -1.0, 2.0, null), P("panels", "IntVec2Param", 0.0, 32.0, null), P("align", "Enum", null, null, new[] { "center", "edge" }), P("width", "Length", 0.004, 0.1, null), P("width_var", "Float", 0.0, 1.0, null), P("ripple_spacing", "Length", 0.001, 0.05, null), P("ripple_depth", "Float", 0.0, 1.0, null), P("wander", "Length", 0.0, 0.02, null), P("undercut", "Float", 0.0, 1.0, null), P("halo_width", "Length", 0.0, 0.1, null), P("rough", "Float", 0.0, 1.0, null), P("spatter", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("white_noise", 1, "out", [], [], [("out", "Gray")], [P("cells", "Int", 1.0, 4096.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);
        Reg("wood_grain", 3, "grain", [], [("uv", "Vec2"), ("id", "Id")], [("grain", "Gray"), ("height", "Gray"), ("checks", "Gray"), ("knots", "Gray")], [P("ring_scale", "Float", 1.0, 40.0, null), P("ring_warp", "Float", 0.0, 1.0, null), P("ring_strength", "Float", 0.0, 1.0, null), P("fiber_scale", "Int", 16.0, 1024.0, null), P("fiber_strength", "Float", 0.0, 1.0, null), P("splinters", "Float", 0.0, 1.0, null), P("knots", "Float", 0.0, 1.0, null), P("knot_size", "Length", 0.002, 0.03, null), P("checks", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null), P("direction", "Enum", null, null, new[] { "auto", "x", "y" })]);
        Reg("worley", 4, "f1", [], [], [("f1", "Gray"), ("f2", "Gray"), ("id", "Gray"), ("edge", "Gray"), ("border", "Gray")], [P("scale", "Int", 1.0, 1024.0, null), P("jitter", "Float", 0.0, 1.0, null), P("metric", "Enum", null, null, new[] { "euclid", "manhattan", "chebyshev" }), P("seed", "Seed", 0.0, 4294967295.0, null), P("stretch", "Int", 1.0, 16.0, null), P("along", "Enum", null, null, new[] { "y", "x" }), P("bend", "Float", 0.0, 1.0, null)]);
        Reg("worley3d", 1, "f1", [("position", "Vec3")], [], [("f1", "Gray"), ("f2", "Gray"), ("edge", "Gray"), ("id", "Gray")], [P("scale", "Float", 0.01, 1000.0, null), P("jitter", "Float", 0.0, 1.0, null), P("seed", "Seed", 0.0, 4294967295.0, null)]);

        return map;
    }
}
