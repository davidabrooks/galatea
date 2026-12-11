// HudRender.cs (2026-12-11, David via Galatea 008): 'hudrender <attachment> [debug]' — a READ-ONLY live picture
// of one worn HUD. Exports the linkset's viewer-facing faces to hud.json + texture PNGs in a folder under the
// textures dir, then vision/hud_render.py composites them into hud.png (the `look` delivery shape, 2D).
//   geometry: LibreMetaverse's own MeshFoundry (the scene mesher's library) — per-face normals/UVs from the
//     generated mesh, so the display face is computed, not guessed; faces are matched back to TextureEntry
//     indices, which are the touch coordinates Galatea already uses.
//   textures: TextureVision (the `texture save` fetcher). A texture that will not download becomes a labelled
//     placeholder in the manifest — never a crash, never a silently dropped prim.
// STRICTLY read-only: no Grab/Touch/edit calls anywhere below; the only sim traffic is texture downloads.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using LibreMetaverse;
using LibreMetaverse.Rendering;
using SlTextureVision;
using Path = System.IO.Path;   // LibreMetaverse.Rendering has its own Path

namespace GalatayText;

public static partial class Program
{
    static readonly string HudPy = Env("GT_HUD_PY", "/workspace/galatea-sl-repo/vision/hud_render.py");
    static readonly string HudPython = Env("GT_HUD_PYTHON", "/home/box/tools/imgvenv/bin/python");

    // ---- pure parts (tested) -------------------------------------------------

    // pure: 'hudrender' words -> (selector, debug). 'debug' anywhere is the overlay flag; the rest is the name.
    internal static (string selector, bool debug) HudRenderArgs(string[] tokens)
    {
        bool debug = false; var words = new List<string>();
        foreach (var t in tokens ?? Array.Empty<string>())
        {
            if (string.Equals(t, "debug", StringComparison.OrdinalIgnoreCase)) { debug = true; continue; }
            if (t.Length > 0) words.Add(t);
        }
        return (string.Join(" ", words).Trim(), debug);
    }

    // pure: Andrew monotone chain over (x, y) carrying (u, v); CCW, first point not repeated.
    // Collinear interior points are dropped; a fully collinear set collapses to its two endpoints.
    internal static List<(float x, float y, float u, float v)> HudHull(IReadOnlyList<(float x, float y, float u, float v)> pts)
    {
        var sorted = pts.GroupBy(p => (p.x, p.y)).Select(g => g.First())
                        .OrderBy(p => p.x).ThenBy(p => p.y).ToList();
        if (sorted.Count <= 2) return sorted;
        static float Cross((float x, float y, float u, float v) o, (float x, float y, float u, float v) a, (float x, float y, float u, float v) b)
            => (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);
        var lower = new List<(float x, float y, float u, float v)>();
        foreach (var p in sorted)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0) lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }
        var upper = new List<(float x, float y, float u, float v)>();
        for (int i = sorted.Count - 1; i >= 0; i--)
        {
            var p = sorted[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0) upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }
        lower.RemoveAt(lower.Count - 1); upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    // pure: polygon area (shoelace, absolute) of a hull from HudHull.
    internal static double HudHullArea(IReadOnlyList<(float x, float y, float u, float v)> hull)
    {
        double a = 0;
        for (int i = 0; i < hull.Count; i++)
        {
            var p = hull[i]; var q = hull[(i + 1) % hull.Count];
            a += (double)p.x * q.y - (double)q.x * p.y;
        }
        return Math.Abs(a) / 2;
    }

    internal const float HudFaceMinNz = 0.25f;   // a face this far toward the viewer counts as facing her

    // pure: which of a prim's mesh faces to draw — the viewer-facing ones (normal toward +Z in attachment
    // space, real projected area, not tint-transparent), plus always the single most-facing face so a prim
    // never silently vanishes (an edge-on button still shows as its sliver).
    internal static List<int> HudPickFaces(IReadOnlyList<(float nz, double area, float alpha)> faces)
    {
        var pick = new List<int>(); int best = -1;
        for (int i = 0; i < faces.Count; i++)
        {
            var f = faces[i];
            if (f.alpha < 0.01f || f.area <= 1e-9) continue;
            if (best < 0 || f.nz > faces[best].nz) best = i;
            if (f.nz >= HudFaceMinNz) pick.Add(i);
        }
        if (best >= 0 && !pick.Contains(best)) pick.Add(best);
        pick.Sort();
        return pick;
    }

    // pure: how a face renders. blankWhy = TextureVision.KnownBlank's note for the texture (or null).
    // 'solid' = the viewer shows the tint over a blank/white base; 'skip' = the face shows nothing at all.
    internal static (string mode, string reason) HudFaceMode(UUID tex, float alpha, UUID renderMat, string blankWhy)
    {
        if (alpha < 0.01f) return ("skip", "fully transparent face");
        if (renderMat != UUID.Zero) return ("placeholder", "glTF material face (not rendered)");
        if (tex == UUID.Zero || tex == Primitive.TextureEntry.WHITE_TEXTURE) return ("solid", null);
        if (blankWhy != null && (blankWhy.Contains("transparent") || blankWhy.Contains("invisible"))) return ("skip", blankWhy);
        if (blankWhy == "media placeholder") return ("placeholder", "media face");
        return ("texture", null);
    }

    // pure: a mesh face's TextureEntry index — the reference match when MeshFoundry kept the face object,
    // else the mesh face's ordinal (MeshFoundry emits faces in TextureEntry order).
    internal static int HudTeIndex(int ordinal, int refIndex) => refIndex >= 0 ? refIndex : ordinal;

    // ---- manifest DTOs --------------------------------------------------------

    sealed class HudFaceOut
    {
        [JsonPropertyName("link")] public int Link { get; set; }
        [JsonPropertyName("face")] public int Face { get; set; }
        [JsonPropertyName("mode")] public string Mode { get; set; } = "skip";
        [JsonPropertyName("reason")] public string Reason { get; set; }
        [JsonPropertyName("tex")] public string Tex { get; set; }
        [JsonPropertyName("png")] public string Png { get; set; }
        [JsonPropertyName("rgba")] public float[] Rgba { get; set; } = new float[4];
        [JsonPropertyName("repeat")] public float[] Repeat { get; set; } = new float[2];
        [JsonPropertyName("offset")] public float[] Offset { get; set; } = new float[2];
        [JsonPropertyName("rotation")] public float Rotation { get; set; }
        [JsonPropertyName("poly")] public float[][] Poly { get; set; } = Array.Empty<float[]>();
        [JsonPropertyName("uv")] public float[][] Uv { get; set; } = Array.Empty<float[]>();
        [JsonPropertyName("z")] public double Z { get; set; }
        [JsonPropertyName("nz")] public double Nz { get; set; }
        [JsonPropertyName("approx")] public bool Approx { get; set; }
    }

    sealed class HudManifest
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("attachment_point")] public string AttachmentPoint { get; set; } = "";
        [JsonPropertyName("debug")] public bool Debug { get; set; }
        [JsonPropertyName("prim_count")] public int PrimCount { get; set; }
        [JsonPropertyName("faces")] public List<HudFaceOut> Faces { get; set; } = new();
        [JsonPropertyName("notes")] public List<string> Notes { get; set; } = new();
    }

    // ---- the command ----------------------------------------------------------

    static async Task<string> HudRenderCmd(string rest)
    {
        var (selector, debug) = HudRenderArgs(Tokenize(rest ?? "").ToArray());
        if (selector.Length == 0) return "usage: hudrender <attachment name|ao|item/object uuid> [debug]";
        var roots = WornPrims(); await EnsureProperties(Sim, roots);
        var m = MatchAttachment(selector, roots);
        if (m.Count == 0) return $"no worn attachment matches '{selector}'; worn: {string.Join(", ", roots.Select(r => r.Properties?.Name ?? "?"))}";
        if (m.Count > 1) return $"'{selector}' matches {m.Count}: {string.Join(", ", m.Select(r => r.Properties?.Name))}";
        var root = m[0];
        var prims = LinkPrims(root); await EnsureProperties(Sim, prims);
        var name = root.Properties?.Name ?? "hud";
        var folder = Path.Combine(TextureDir, "hud-" + TextureVision.SafeName(name) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);

        var man = new HudManifest { Name = name, AttachmentPoint = root.PrimData.AttachmentPoint.ToString(), Debug = debug, PrimCount = prims.Count };
        var mf = new MeshFoundry();
        var pending = new List<(HudFaceOut dto, Primitive.TextureEntryFace te)>();   // mode "texture" until its download resolves

        for (int li = 0; li < prims.Count; li++)
        {
            var p = prims[li];
            // this prim in attachment space (SceneExport's composition: local offset rotated by the root, then the root's own)
            Vector3 pos; Quaternion rot;
            if (li == 0) { pos = p.Position; rot = p.Rotation; }
            else { pos = root.Position + p.Position * root.Rotation; rot = root.Rotation * p.Rotation; }

            FacetedMesh fm = null;
            bool canMesh = p.PrimData.PCode == PCode.Prim && (p.Sculpt == null || p.Sculpt.Type == SculptType.None);
            if (canMesh) { try { fm = mf.GenerateFacetedMesh(p, DetailLevel.High); } catch { fm = null; } }

            if (fm != null)
            {
                var cand = new List<(int teIdx, Primitive.TextureEntryFace te, List<(float x, float y, float u, float v)> hull, float nz, double z, double area)>();
                for (int k = 0; k < fm.Faces.Count; k++)
                {
                    var f = fm.Faces[k];
                    var tef = f.TextureFace ?? p.Textures?.DefaultTexture;
                    if (tef == null || f.Vertices.Count == 0) continue;
                    int refIdx = -1;
                    if (f.TextureFace != null && p.Textures != null)
                        for (int i = 0; i < p.Textures.FaceTextures.Length; i++)
                            if (ReferenceEquals(p.Textures.FaceTextures[i], f.TextureFace)) { refIdx = i; break; }
                    var verts = f.Vertices.ToList();
                    mf.TransformTexCoords(verts, Vector3.Zero, tef, p.Scale);
                    var pts = new List<(float x, float y, float u, float v)>(verts.Count);
                    double nzSum = 0, zSum = 0;
                    foreach (var v in verts)
                    {
                        var ap = pos + (v.Position * p.Scale) * rot;
                        var an = v.Normal * rot;
                        pts.Add((ap.X, ap.Y, v.TexCoord.X, v.TexCoord.Y));
                        nzSum += an.Z; zSum += ap.Z;
                    }
                    var hull = HudHull(pts);
                    cand.Add((HudTeIndex(k, refIdx), tef, hull, (float)(nzSum / verts.Count), zSum / verts.Count, HudHullArea(hull)));
                }
                foreach (var ci in HudPickFaces(cand.Select(c => (c.nz, c.area, c.te.RGBA.A)).ToList()))
                {
                    var c = cand[ci];
                    if (c.hull.Count < 3) { man.Notes.Add($"link {li + 1} face {c.teIdx}: edge-on sliver, not drawn"); continue; }
                    var dto = HudFaceDto(li + 1, c.teIdx, c.te, c.hull, c.z, c.nz, approx: false);
                    if (dto.Mode == "skip") continue;
                    man.Faces.Add(dto);
                    if (dto.Mode == "texture") pending.Add((dto, c.te));
                }
            }
            else
            {
                // mesh / sculpt / degenerate prim: its XY footprint with face 0's texture, flagged approx.
                // ponytail: footprint only — ceiling = a non-flat mesh panel draws flat; the debug overlay and
                // the manifest note say so, and HUD panels are overwhelmingly real prims (handled above).
                var tef = (p.Textures?.FaceTextures.Length > 0 ? p.Textures.FaceTextures[0] : null) ?? p.Textures?.DefaultTexture;
                man.Notes.Add($"link {li + 1} '{p.Properties?.Name ?? "?"}': {(p.PrimData.PCode == PCode.Prim ? "sculpt/degenerate" : "mesh")} prim — outline only");
                if (tef == null) continue;
                var corners = new[] { (-1f, -1f), (1f, -1f), (1f, 1f), (-1f, 1f) }
                    .Select(cn =>
                    {
                        var ap = pos + new Vector3(cn.Item1 * p.Scale.X / 2, cn.Item2 * p.Scale.Y / 2, 0) * rot;
                        return (ap.X, ap.Y, (cn.Item1 + 1) / 2, (cn.Item2 + 1) / 2);
                    }).ToList();
                var dto = HudFaceDto(li + 1, 0, tef, corners, pos.Z, (Vector3.UnitZ * rot).Z, approx: true);
                if (dto.Mode == "skip") continue;
                man.Faces.Add(dto);
                if (dto.Mode == "texture") pending.Add((dto, tef));
            }
        }

        // downloads (the shared TextureVision cache: repeat renders of the same HUD are cheap)
        var want = pending.Select(x => x.te.TextureID).Distinct().ToList();
        var got = new Dictionary<UUID, SavedTexture>();
        using (var gate = new SemaphoreSlim(4))
            await Task.WhenAll(want.Select(async id =>
            {
                await gate.WaitAsync();
                try { got[id] = await TV.SaveTextureAsync(id); } finally { gate.Release(); }
            }));
        foreach (var (dto, te) in pending)
        {
            var r = got[te.TextureID];
            if (r.Ok) dto.Png = r.PngPath;
            else { dto.Mode = "placeholder"; dto.Reason = r.Error ?? "download failed"; }
        }

        var jsonPath = Path.Combine(folder, "hud.json");
        await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(man, new JsonSerializerOptions { WriteIndented = true }));
        int textured = man.Faces.Count(f => f.Mode == "texture"), placeholders = man.Faces.Count(f => f.Mode == "placeholder");
        Log("hudrender", $"'{name}': {man.Faces.Count} faces ({textured} textured, {placeholders} placeholders) -> {jsonPath}");
        return await RunHudPy(folder, name, man.Faces.Count);
    }

    static HudFaceOut HudFaceDto(int link, int face, Primitive.TextureEntryFace te, List<(float x, float y, float u, float v)> hull, double z, double nz, bool approx)
    {
        TextureVision.KnownBlank.TryGetValue(te.TextureID, out var blankWhy);
        var (mode, reason) = HudFaceMode(te.TextureID, te.RGBA.A, te.RenderMaterialID, blankWhy);
        return new HudFaceOut
        {
            Link = link, Face = face, Mode = mode, Reason = reason, Tex = te.TextureID.ToString(),
            Rgba = new[] { te.RGBA.R, te.RGBA.G, te.RGBA.B, te.RGBA.A },
            Repeat = new[] { te.RepeatU, te.RepeatV }, Offset = new[] { te.OffsetU, te.OffsetV }, Rotation = te.Rotation,
            Poly = hull.Select(h => new[] { h.x, h.y }).ToArray(), Uv = hull.Select(h => new[] { h.u, h.v }).ToArray(),
            Z = z, Nz = nz, Approx = approx,
        };
    }

    static async Task<string> RunHudPy(string folder, string name, int faceCount)
    {
        if (!File.Exists(HudPy)) return $"hudrender failed: {HudPy} not found (set GT_HUD_PY)";
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo(HudPython) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(HudPy); psi.ArgumentList.Add(folder);
        var pr = Process.Start(psi)!;
        var outText = new System.Text.StringBuilder(); var errText = new System.Text.StringBuilder();
        pr.OutputDataReceived += (_, e) => { if (e.Data != null) lock (outText) outText.AppendLine(e.Data); };
        pr.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (errText) errText.AppendLine(e.Data); };
        pr.BeginOutputReadLine(); pr.BeginErrorReadLine();
        string Result() { lock (outText) lock (errText) return pr.ExitCode == 0 ? outText.ToString().Trim() : $"hudrender failed: compositor exit {pr.ExitCode}: {(errText.ToString() + outText).Trim()}"; }
        var done = pr.WaitForExitAsync().ContinueWith(_ => { var r = Result(); Log("hudrender", r.Replace('\n', ' ')); return r; });
        int wait = int.TryParse(Env("GT_HUD_WAIT_S", "60"), out var ws) && ws > 0 ? ws : 60;
        if (await Task.WhenAny(done, Task.Delay(Jitter.Of(TimeSpan.FromSeconds(Math.Max(1, wait - sw.Elapsed.TotalSeconds))))) == done)
        {
            var r = await done;
            return r.StartsWith("hudrender failed") ? r : $"hud render of '{name}' ({faceCount} faces): {r}";
        }
        return $"hudrender: still rendering after {sw.Elapsed.TotalSeconds:F0} s; the PNG path will be logged as [hudrender]";
    }
}
