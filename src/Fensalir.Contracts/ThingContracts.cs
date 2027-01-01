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
