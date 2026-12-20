using System.Numerics;

namespace Yeti.Backend;

/// <summary>
/// Contract v2's coordinate conventions (D-077; docs/design/native-vulkan.md D4, Conventions). v2 is Vulkan-native:
/// clip space Y-down, depth 0..1, rectangles (viewports, scissors, clears) measured from the top-left of the target,
/// <c>gl_FragCoord</c> from the top-left, and reverse-Z on the full tier. The portable adapter converts rectangles for its
/// v1 device, whose memory keeps GL's layout, and keeps standard depth.
/// </summary>
/// <param name="TopRowFirst">
/// A target's memory row 0 is the image's top row, so a readback is top-down (full tier). False on the portable tier,
/// where v1 backends keep GL's off-screen layout (memory row 0 is the bottom).
/// </param>
/// <param name="ReverseZ">
/// Depth is reversed (full tier, Q6): near is 1, far (infinity) is 0, depth tests use greater, and depth clears to 0.
/// The portable tier keeps standard depth (near 0, far 1, less).
/// </param>
internal readonly record struct GpuConventions2(bool TopRowFirst, bool ReverseZ)
{
    /// <summary>The full tier's conventions: top row first, reverse-Z.</summary>
    public static GpuConventions2 Full => new(true, true);

    /// <summary>The portable tier's conventions on a v1 device with <paramref name="v1"/>: its memory layout, standard depth.</summary>
    public static GpuConventions2 Portable(in GpuConventions v1) => new(!v1.OffscreenFlipY, false);

    /// <summary>The depth value of the far plane, which depth attachments clear to: 0 with reverse-Z, else 1.</summary>
    public float FarDepth => ReverseZ ? 0f : 1f;

    /// <summary>The depth value of the near plane: 1 with reverse-Z, else 0.</summary>
    public float NearDepth => ReverseZ ? 1f : 0f;

    /// <summary>
    /// The depth test that means <paramref name="standard"/> (written for standard depth, where nearer is less) under
    /// these conventions: with reverse-Z, less becomes greater and the other way round.
    /// </summary>
    public CompareOp DepthCompare(CompareOp standard) => !ReverseZ ? standard : standard switch
    {
        CompareOp.Less => CompareOp.Greater,
        CompareOp.LessEqual => CompareOp.GreaterEqual,
        CompareOp.Greater => CompareOp.Less,
        CompareOp.GreaterEqual => CompareOp.LessEqual,
        _ => standard,
    };

    /// <summary>
    /// A v2 rectangle (top-left origin, Y down) as the memory rows of a target <paramref name="targetHeight"/> rows high
    /// hold it: the same rows when <see cref="TopRowFirst"/>, else flipped, which is the v1 device's GL window
    /// coordinates (bottom-left origin) the portable adapter passes on.
    /// </summary>
    public RectI ToMemoryRows(in RectI rect, int targetHeight) =>
        TopRowFirst ? rect : new RectI(rect.X, targetHeight - rect.Y - rect.Height, rect.Width, rect.Height);

    /// <summary>
    /// A perspective projection in these conventions (C# builds v2 projections directly, design D4): right-handed view
    /// space looking down −Z, clip Y down (the image's top is NDC −1), depth 0..1. With <see cref="ReverseZ"/> the far
    /// plane is at infinity and depth is 1 at <paramref name="near"/>, falling towards 0; otherwise standard depth
    /// (0 at near, 1 at <paramref name="far"/>).
    /// </summary>
    /// <param name="fovY">The vertical field of view, in radians.</param>
    /// <param name="aspect">Width over height.</param>
    /// <param name="near">The near plane distance (positive).</param>
    /// <param name="far">The far plane distance, used without reverse-Z only.</param>
    public Matrix4x4 Perspective(float fovY, float aspect, float near, float far)
    {
        var y = 1f / MathF.Tan(fovY * 0.5f);
        var m = default(Matrix4x4);
        m.M11 = y / aspect;
        m.M22 = -y; // Y down: view +Y (up) lands on NDC −1 (the top row)
        m.M34 = -1f; // w = −z_view
        if (ReverseZ)
        {
            // z_ndc = near / −z_view: 1 at the near plane, 0 at infinity.
            m.M43 = near;
        }
        else
        {
            // z_ndc = (far z_view + near far) / ((near − far) · −z_view): 0 at the near plane, 1 at the far one.
            m.M33 = far / (near - far);
            m.M43 = near * far / (near - far);
        }
        return m;
    }
}
