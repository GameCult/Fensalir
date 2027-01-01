using System.Numerics;
using Fensalir.Contracts.Input;

namespace Fensalir.Contracts;

/// <summary>
/// Declarative per-node transform override forwarded to Thing 3.0 <c>thing_host_set_node_transforms</c>.
/// </summary>
public readonly record struct ThingNodeTransformSpec(
    string NodeId,
    Vector2? Translate = null,
    float? RotationRad = null,
    Vector2? Scale = null,
    double? ZOrder = null,
    bool? Visible = null);

/// <summary>
/// Snapshot of Thing 3.0 host interaction hints (<c>ThingHostHints</c>).
/// </summary>
public readonly record struct ThingHostHintsSnapshot(
    bool WantsPointer,
    bool WantsWheel,
    bool WantsPointerHandler,
    bool OverSurface,
    bool WantsKeyboard,
    CursorShape CursorShape,
    bool Dragging,
    bool DragOverSurface);

/// <summary>
/// Embedded host-rendered region emitted by a Thing 3.0 <c>EmbedNode</c> (<c>THING_BATCH_EMBED</c>).
/// <see cref="X"/>, <see cref="Y"/>, <see cref="Width"/>, and <see cref="Height"/> are in logical pixels.
/// </summary>
public readonly record struct ThingEmbedSlot(
    string SlotKind,
    string SlotId,
    float X,
    float Y,
    float Width,
    float Height,
    float Opacity,
    int ClipId);

/// <summary>
/// Snapshot of an active Thing 3.0 pointer drag (<c>ThingActiveDrag</c>).
/// </summary>
public readonly record struct ThingActiveDragSnapshot(
    bool Active,
    bool OverSurface,
    string Payload,
    string SourceNode,
    Vector2 Position);

/// <summary>
/// Declarative schema member descriptor forwarded to Thing 3.0 <c>thing_host_register_schema</c>
/// (<c>ThingStateMember</c> / <c>SchemaCatalogMember</c>).
/// </summary>
/// <param name="Name">Required non-empty UTF-8 member name.</param>
/// <param name="Slot">Unique 0-based MessagePack array slot index within the state record.</param>
/// <param name="TypeName">
/// CultCache / .NET type name (for example <c>"System.String"</c>, <c>"System.Int64"</c>,
/// <c>"System.Double"</c>, <c>"System.Boolean"</c>, <c>"System.Byte[]"</c>, <c>"System.Object"</c>,
/// or a target schema ID for references). When empty, <c>thing_host_register_schema</c> defaults to
/// <c>"System.Object"</c>.
/// </param>
/// <param name="TargetSchema">Optional target schema ID when <paramref name="IsReference"/> is true.</param>
/// <param name="IndexAlias">Optional index alias name.</param>
/// <param name="IsReference">Whether this member holds a reference to <paramref name="TargetSchema"/>.</param>
/// <param name="IsMany">Whether this member is a multi-valued collection.</param>
/// <param name="IsName">Whether this member acts as the record's display name.</param>
public readonly record struct ThingStateMemberSpec(
    string Name,
    uint Slot,
    string TypeName,
    string? TargetSchema = null,
    string? IndexAlias = null,
    bool IsReference = false,
    bool IsMany = false,
    bool IsName = false);
