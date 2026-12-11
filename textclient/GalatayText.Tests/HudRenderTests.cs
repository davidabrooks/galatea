using GalatayText;
using LibreMetaverse;
using Xunit;

namespace GalatayText.Tests;

/// <summary>2026-12-11: hudrender's offline logic — arg parsing, face hulls, the viewer-facing face pick,
/// and the per-face render mode (the live render itself is Galatea's in-world check).</summary>
public class HudRenderTests
{
    static readonly UUID Tex = new("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    static readonly UUID Mat = new("11111111-2222-3333-4444-555555555555");
    static readonly UUID White = Primitive.TextureEntry.WHITE_TEXTURE;

    [Fact]
    public void Args_selector_and_debug()
    {
        Assert.Equal(("ao", false), Program.HudRenderArgs(new[] { "ao" }));
        Assert.Equal(("Vista AO", true), Program.HudRenderArgs(new[] { "Vista", "AO", "debug" }));
        Assert.Equal(("maitreya", true), Program.HudRenderArgs(new[] { "DEBUG", "maitreya" }));
        Assert.Equal(("", true), Program.HudRenderArgs(new[] { "debug" }));
        Assert.Equal(("", false), Program.HudRenderArgs(Array.Empty<string>()));
    }

    static List<(float x, float y, float u, float v)> P(params (float, float)[] xy)
        => xy.Select(p => (p.Item1, p.Item2, 0f, 0f)).ToList();

    [Fact]
    public void Hull_square_drops_interior_and_duplicates()
    {
        var hull = Program.HudHull(P((0, 0), (1, 0), (1, 1), (0, 1), (0.5f, 0.5f), (1, 0), (0, 0)));
        Assert.Equal(4, hull.Count);
        Assert.Equal(1.0, Program.HudHullArea(hull), 6);
    }

    [Fact]
    public void Hull_collinear_collapses_to_endpoints()
    {
        var hull = Program.HudHull(P((0, 0), (1, 1), (2, 2), (3, 3)));
        Assert.Equal(2, hull.Count);
        Assert.Equal(0.0, Program.HudHullArea(hull), 6);
        Assert.Single(Program.HudHull(P((2, 2))));
    }

    [Fact]
    public void Hull_area_triangle()
        => Assert.Equal(2.0, Program.HudHullArea(Program.HudHull(P((0, 0), (2, 0), (0, 2)))), 6);

    [Fact]
    public void Pick_faces_viewer_facing_plus_best()
    {
        // 0: front cap, 1: thin side (nz too low), 2: back cap -> only the front cap passes, and it is also best
        Assert.Equal(new List<int> { 0 }, Program.HudPickFaces(new List<(float, double, float)> { (0.99f, 0.15, 1f), (0.05f, 0.006, 1f), (-1f, 0.15, 1f) }));
        // nothing faces her well (rotated prim): the most-facing face still draws
        Assert.Equal(new List<int> { 1 }, Program.HudPickFaces(new List<(float, double, float)> { (0.10f, 0.02, 1f), (0.20f, 0.02, 1f) }));
        // a transparent best face does not count; the next visible one is the fallback
        Assert.Equal(new List<int> { 1 }, Program.HudPickFaces(new List<(float, double, float)> { (0.99f, 0.15, 0f), (0.30f, 0.15, 1f) }));
        // everything transparent: nothing draws
        Assert.Empty(Program.HudPickFaces(new List<(float, double, float)> { (0.99f, 0.15, 0f), (0.5f, 0.15, 0.005f) }));
        // zero-area sliver never passes the facing test even at nz 1
        Assert.Equal(new List<int> { 1 }, Program.HudPickFaces(new List<(float, double, float)> { (1f, 0.0, 1f), (0.3f, 0.02, 1f) }));
    }

    [Theory]
    [InlineData("solid", true, false, false, null)]            // no texture at all -> tint over blank
    [InlineData("solid", false, false, true, null)]            // white texture -> solid tint
    [InlineData("texture", false, false, false, null)]         // ordinary face texture
    [InlineData("texture", false, false, false, "default plywood")]
    [InlineData("skip", false, false, false, "transparent")]
    [InlineData("skip", false, false, false, "invisible (alt)")]
    [InlineData("placeholder", false, false, false, "media placeholder")]
    [InlineData("placeholder", false, true, false, null)]      // glTF material wins over the TE texture
    public void Face_mode(string want, bool zeroTex, bool material, bool white, string blankWhy)
    {
        var tex = zeroTex ? UUID.Zero : white ? White : Tex;
        var (mode, _) = Program.HudFaceMode(tex, 1f, material ? Mat : UUID.Zero, blankWhy);
        Assert.Equal(want, mode);
    }

    [Fact]
    public void Face_mode_transparent_tint_skips_first()
    {
        var (mode, reason) = Program.HudFaceMode(Tex, 0f, UUID.Zero, null);
        Assert.Equal("skip", mode);
        Assert.Equal("fully transparent face", reason);
    }

    [Fact]
    public void Te_index_prefers_reference_match()
    {
        Assert.Equal(3, Program.HudTeIndex(3, -1));
        Assert.Equal(5, Program.HudTeIndex(3, 5));
    }
}
