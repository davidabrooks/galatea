"""hud_render.py <folder>: composite a worn-HUD export into one PNG (2026-12-11).

The client's `hudrender` command (textclient/galatay-text/HudRender.cs) writes <folder>/hud.json:
each drawn face of the HUD linkset with its outline polygon + per-vertex UVs in attachment space
(metres, attach point at 0,0, +x right, +y up), its tint, and either a downloaded texture PNG,
a solid-tint fill, or a placeholder reason. This script lays those faces out orthographically
(painter's order by depth), applies tint/alpha, and saves <folder>/hud.png.

READ-ONLY picture maths only: nothing here talks to the client or the sim.

Prints the PNG path, then one JSON summary line (same shape as look.py's).
"""
import json, os, sys
import numpy as np
from PIL import Image, ImageDraw, ImageFont

MAX_SIDE = 1600   # canvas long side, px
MIN_SIDE = 640    # tiny HUDs still come out legible
PAD = 28          # px around the content


# ---------- pure layout / mapping ----------

def layout(polys, origin=(0.0, 0.0), max_side=MAX_SIDE, min_side=MIN_SIDE, pad=PAD):
    """World (HUD-space) -> pixel mapping fitting every polygon plus the attach origin.
    Returns (scale, to_px, (canvas_w, canvas_h)); to_px(x, y) flips y (world up = image up)."""
    xs = [origin[0]] + [p[0] for poly in polys for p in poly]
    ys = [origin[1]] + [p[1] for poly in polys for p in poly]
    minx, maxx, miny, maxy = min(xs), max(xs), min(ys), max(ys)
    w, h = max(maxx - minx, 1e-6), max(maxy - miny, 1e-6)
    scale = min((max_side - 2 * pad) / w, (max_side - 2 * pad) / h)
    if scale * max(w, h) < min_side:
        scale = min_side / max(w, h)
    cw, ch = int(round(w * scale)) + 2 * pad, int(round(h * scale)) + 2 * pad

    def to_px(x, y):
        return ((x - minx) * scale + pad, (maxy - y) * scale + pad)

    return scale, to_px, (cw, ch)


def fit_affine(src, dst):
    """Least-squares affine [s -> d] over paired 2D points: returns a 2x3 array or None if degenerate."""
    if len(src) < 3:
        return None
    a = np.array([[s[0], s[1], 1.0] for s in src], dtype=np.float64)
    b = np.array(dst, dtype=np.float64)
    if np.linalg.matrix_rank(a) < 3:
        return None
    sol, *_ = np.linalg.lstsq(a, b, rcond=None)
    return sol.T  # rows: d0 = m00*s0 + m01*s1 + m02 ; d1 = m10*s0 + m11*s1 + m12


def apply_affine(m, pts):
    pts = np.asarray(pts, dtype=np.float64)
    return pts @ m[:, :2].T + m[:, 2]


# ---------- face rendering ----------

def checkerboard(w, h, cell=16):
    yy, xx = np.mgrid[0:h, 0:w]
    c = (((xx // cell) + (yy // cell)) % 2).astype(np.float32)
    g = 0.16 + 0.05 * c
    img = np.dstack([g, g, g, np.ones_like(g)])
    return img


def sample_texture(tex, uv_of_px):
    """tex: (H, W, 4) float 0..1 as PIL loads it (row 0 = image top).
    uv_of_px: (..., 2) UV coords; v = 1 samples the image's top row (the viewer's UV space).
    UVs wrap (repeat/offset fall out of the exported per-vertex UVs). Bilinear."""
    th, tw = tex.shape[:2]
    u = np.mod(uv_of_px[..., 0], 1.0) * tw - 0.5
    v = np.mod(1.0 - uv_of_px[..., 1], 1.0) * th - 0.5
    x0 = np.floor(u).astype(np.int64); y0 = np.floor(v).astype(np.int64)
    fx = (u - x0)[..., None]; fy = (v - y0)[..., None]
    x0 %= tw; y0 %= th; x1 = (x0 + 1) % tw; y1 = (y0 + 1) % th
    top = tex[y0, x0] * (1 - fx) + tex[y0, x1] * fx
    bot = tex[y1, x0] * (1 - fx) + tex[y1, x1] * fx
    return top * (1 - fy) + bot * fy


def polygon_mask(size_wh, poly_px):
    m = Image.new("L", size_wh, 0)
    ImageDraw.Draw(m).polygon([tuple(p) for p in poly_px], fill=255)
    return np.asarray(m, dtype=np.float32) / 255.0


def render_face(canvas, face, to_px, load_tex):
    """Composite one face onto the float RGBA canvas. Returns 'drawn' | 'placeholder' | 'skipped'.
    ponytail: the face outline is the convex hull of its mesh vertices (the exporter sends hulls);
    a concave face would over-paint its notch — ceiling = exotic prim shapes, fine for HUD panels."""
    poly = face["poly"]
    if len(poly) < 3:
        return "skipped"
    poly_px = [to_px(x, y) for x, y in poly]
    xs = [p[0] for p in poly_px]; ys = [p[1] for p in poly_px]
    x0, y0 = max(int(np.floor(min(xs))), 0), max(int(np.floor(min(ys))), 0)
    x1, y1 = min(int(np.ceil(max(xs))), canvas.shape[1]), min(int(np.ceil(max(ys))), canvas.shape[0])
    if x1 <= x0 or y1 <= y0:
        return "skipped"
    mask = polygon_mask((x1 - x0, y1 - y0), [(px - x0, py - y0) for px, py in poly_px])
    if not mask.any():
        return "skipped"
    rgba = [float(c) for c in face["rgba"]]
    mode = face["mode"]
    tile = np.zeros((y1 - y0, x1 - x0, 4), dtype=np.float32)

    if mode == "texture":
        tex = load_tex(face.get("png"))
        aff = fit_affine(face["uv"], poly)  # uv -> world
        if tex is None or aff is None:
            mode = face["mode"] = "placeholder"
            face["reason"] = face.get("reason") or ("texture unreadable" if tex is None else "degenerate UV map")
        else:
            inv = fit_affine(poly, face["uv"])  # world -> uv
            gy, gx = np.mgrid[y0:y1, x0:x1]
            # pixel centre -> world: invert to_px by hand (to_px is affine: px = (x-minx)*s+pad, py = (maxy-y)*s+pad)
            wx = (gx + 0.5 - to_px.off[0]) / to_px.scale + to_px.off[1]
            wy = to_px.off[2] - (gy + 0.5 - to_px.off[3]) / to_px.scale
            uv = apply_affine(inv, np.dstack([wx, wy]))
            sampled = sample_texture(tex, uv)
            tile[..., :3] = sampled[..., :3] * np.array(rgba[:3], dtype=np.float32)
            tile[..., 3] = sampled[..., 3] * rgba[3]
    if mode == "solid":
        tile[..., :3] = np.array(rgba[:3], dtype=np.float32)
        tile[..., 3] = rgba[3]
    if mode == "placeholder":
        tile[..., :3] = np.array(rgba[:3], dtype=np.float32) * 0.55 + 0.20
        tile[..., 3] = max(rgba[3], 0.92)

    a = (tile[..., 3] * mask)[..., None]
    region = canvas[y0:y1, x0:x1]
    region[..., :3] = tile[..., :3] * a + region[..., :3] * (1 - a)
    region[..., 3] = tile[..., 3] * mask + region[..., 3] * (1 - mask)
    canvas[y0:y1, x0:x1] = region
    face["_px"] = poly_px
    return "placeholder" if mode == "placeholder" else "drawn"


# to_px needs its inverse constants; layout() returns a closure, so wrap it with the numbers attached
class Px:
    def __init__(self, scale, to_px, size, off):
        self.scale, self._f, self.size, self.off = scale, to_px, size, off

    def __call__(self, x, y):
        return self._f(x, y)


def make_px(polys, origin=(0.0, 0.0)):
    xs = [origin[0]] + [p[0] for poly in polys for p in poly]
    ys = [origin[1]] + [p[1] for poly in polys for p in poly]
    minx, maxy = min(xs), max(ys)
    scale, to_px, size = layout(polys, origin)
    return Px(scale, to_px, size, (PAD, minx, maxy, PAD))


# ---------- overlay (labels / debug) ----------

def _font(size=13):
    try:
        return ImageFont.load_default(size=size)
    except TypeError:
        return ImageFont.load_default()


def draw_overlays(img, faces, man, px):
    d = ImageDraw.Draw(img, "RGBA")
    debug = bool(man.get("debug"))
    for f in faces:
        if "_px" not in f:
            continue
        poly = f["_px"]
        cx = sum(p[0] for p in poly) / len(poly); cy = sum(p[1] for p in poly) / len(poly)
        w = max(p[0] for p in poly) - min(p[0] for p in poly); h = max(p[1] for p in poly) - min(p[1] for p in poly)
        if f["mode"] == "placeholder":
            d.polygon(poly, outline=(255, 210, 40, 255), width=2)
            if w >= 52 and h >= 30:
                lines = [f"L{f['link']} F{f['face']}", (f.get("tex") or "")[:13], (f.get("reason") or "")[:30]]
                for i, t in enumerate(lines):
                    if t:
                        d.text((cx - 24, cy - 14 + i * 12), t, fill=(255, 235, 160, 255), font=_font(11))
        if debug:
            d.polygon(poly, outline=(255, 255, 255, 200), width=1)
            d.text((cx + 3, cy + 2), f"L{f['link']} F{f['face']}", fill=(120, 255, 140, 255), font=_font(12))
    if debug:
        ox, oy = px(0.0, 0.0)
        d.line([(ox - 12, oy), (ox + 12, oy)], fill=(255, 90, 90, 255), width=2)
        d.line([(ox, oy - 12), (ox, oy + 12)], fill=(255, 90, 90, 255), width=2)
        d.text((ox + 14, oy - 6), man.get("attachment_point", ""), fill=(255, 120, 120, 255), font=_font(12))
    return img


def grid_overlay(img, faces, px):
    """Debug UV grid: a unit-square grid texture warped through each face's own UV map."""
    gh = gw = 128
    yy, xx = np.mgrid[0:gh, 0:gw]
    line = ((xx % 32) < 2) | ((yy % 32) < 2)
    grid = np.zeros((gh, gw, 4), dtype=np.float32)
    grid[..., 0] = 0.2; grid[..., 1] = 0.9; grid[..., 2] = 1.0
    grid[..., 3] = np.where(line, 0.55, 0.0)
    canvas = np.asarray(img.convert("RGBA"), dtype=np.float32) / 255.0
    for f in faces:
        if "_px" not in f or "uv" not in f or len(f["poly"]) < 3:
            continue
        ghost = {"poly": f["poly"], "uv": f["uv"], "rgba": [1, 1, 1, 1], "mode": "texture", "png": None}
        # sample the grid instead of a texture: reuse render_face with a loader that returns the grid
        render_face(canvas, ghost, px, lambda _p, g=grid: g)
    return Image.fromarray((np.clip(canvas, 0, 1) * 255).astype(np.uint8), "RGBA")


# ---------- main ----------

def compose(man, load_tex):
    # manifest "skip" entries are the exporter's accounting for faces it did not draw
    # (transparent / back-facing / zero-area): never painted, but counted here so the
    # summary's skipped total covers every face the exporter saw.
    counts = {"drawn": 0, "placeholders": 0,
              "skipped": sum(1 for f in man.get("faces", []) if f.get("mode") == "skip")}
    faces = [f for f in man.get("faces", []) if f.get("mode") != "skip"]
    polys = [f["poly"] for f in faces if len(f.get("poly", [])) >= 3]
    px = make_px(polys)
    canvas = checkerboard(px.size[0], px.size[1])
    for f in sorted(faces, key=lambda f: (f.get("z", 0.0), f.get("link", 0), f.get("face", 0))):
        r = render_face(canvas, f, px, load_tex)
        counts["placeholders" if r == "placeholder" else r] += 1
    img = Image.fromarray((np.clip(canvas, 0, 1) * 255).astype(np.uint8), "RGBA").convert("RGB")
    if man.get("debug"):
        img = grid_overlay(img.convert("RGBA"), faces, px).convert("RGB")
    img = draw_overlays(img, faces, man, px)
    return img, counts


def main(argv):
    folder = argv[1]
    with open(os.path.join(folder, "hud.json")) as fh:
        man = json.load(fh)
    cache = {}

    def load_tex(path):
        if not path:
            return None
        if path not in cache:
            try:
                cache[path] = np.asarray(Image.open(path).convert("RGBA"), dtype=np.float32) / 255.0
            except Exception:
                cache[path] = None
        return cache[path]

    img, counts = compose(man, load_tex)
    out = os.path.join(folder, "hud.png")
    img.save(out)
    print(out)
    print(json.dumps({"png": out, "prims": man.get("prim_count", 0), "faces": counts["drawn"] + counts["placeholders"],
                      "placeholders": counts["placeholders"], "skipped": counts["skipped"]}))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
