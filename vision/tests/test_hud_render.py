"""hud_render.py (2026-12-11): HUD-space layout, UV affine fit, texture sampling and compositing.

The exporter (client `hudrender`) decides each face's mode; these tests pin the picture maths:
world->pixel layout (y up), the uv<->world affine, wrap sampling (v=1 = image top), painter's
order by depth, and placeholder rendering for undownloadable textures.
"""
import importlib.util, os
import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
_spec = importlib.util.spec_from_file_location("hud_render", os.path.join(HERE, "..", "hud_render.py"))
hud = importlib.util.module_from_spec(_spec); _spec.loader.exec_module(hud)


def test_layout_fits_and_flips_y():
    poly = [[-0.25, -0.15], [0.25, -0.15], [0.25, 0.15], [-0.25, 0.15]]
    scale, to_px, (cw, ch) = hud.layout([poly])
    assert (cw, ch) == (1600, 982)          # 0.5 m wide drives the long side
    assert to_px(0.25, 0.15) == (1572.0, 28.0)   # top-right: high world y = small pixel y
    bx, by = to_px(-0.25, -0.15)
    assert bx == 28.0 and abs(by - 954.4) < 1e-6
    assert scale == 3088.0


def test_layout_includes_attach_origin():
    poly = [[1.0, 1.0], [1.2, 1.0], [1.2, 1.2], [1.0, 1.2]]   # HUD placed away from its point
    px = hud.make_px([poly])
    ox, oy = px(0.0, 0.0)
    assert 0 <= ox < px.size[0] and 0 <= oy < px.size[1]


def test_fit_affine_recovers_known_map():
    uv = [[0, 0], [1, 0], [1, 1], [0, 1]]
    xy = [[2, 3], [4, 3], [4, 5], [2, 5]]
    m = hud.fit_affine(uv, xy)
    assert m is not None
    assert np.allclose(hud.apply_affine(m, [[0.5, 0.5]]), [[3, 4]], atol=1e-9)
    assert hud.fit_affine([[0, 0], [1, 1], [2, 2]], xy[:3]) is None   # collinear = degenerate
    assert hud.fit_affine([[0, 0], [1, 0]], xy[:2]) is None           # too few points


def test_sample_texture_corners_and_wrap():
    tex = np.zeros((2, 2, 4), dtype=np.float32)
    tex[0, 0] = [1, 0, 0, 1]   # top-left red (row 0 = image top)
    tex[0, 1] = [0, 1, 0, 1]
    tex[1, 0] = [0, 0, 1, 1]
    tex[1, 1] = [1, 1, 0, 1]
    one = lambda u, v: hud.sample_texture(tex, np.array([[u, v]]))[0]
    assert np.allclose(one(0.25, 0.75), [1, 0, 0, 1], atol=1e-6)   # v near 1 = top row
    assert np.allclose(one(0.75, 0.25), [1, 1, 0, 1], atol=1e-6)   # v near 0 = bottom row
    assert np.allclose(one(1.25, 0.75), [1, 0, 0, 1], atol=1e-6)   # u wraps (repeat)


def _face(link, face, mode, poly, z, rgba=(1, 1, 1, 1), uv=None, tex=None, reason=None):
    return {"link": link, "face": face, "mode": mode, "poly": poly, "uv": uv or poly,
            "z": z, "rgba": list(rgba), "tex": tex, "reason": reason, "png": tex}


def test_compose_painters_order_solid_and_placeholder():
    sq = lambda x0, y0, x1, y1: [[x0, y0], [x1, y0], [x1, y1], [x0, y1]]
    faces = [
        _face(1, 0, "solid", sq(-0.2, -0.2, 0.2, 0.2), z=0.0, rgba=(1, 0, 0, 1)),          # red base
        _face(2, 0, "solid", sq(0.0, 0.0, 0.2, 0.2), z=0.01, rgba=(0, 0, 1, 1)),           # blue, nearer
        _face(3, 4, "placeholder", sq(-0.2, 0.24, 0.2, 0.4), z=0.0, reason="download timed out"),
        _face(4, 0, "skip", sq(-0.2, -0.4, 0.2, -0.24), z=0.0),                            # never drawn
    ]
    man = {"faces": faces, "prim_count": 4, "debug": False, "attachment_point": "HUDCenter"}
    img, counts = hud.compose(man, lambda p: None)
    assert counts == {"drawn": 2, "placeholders": 1, "skipped": 1}   # the manifest's skip entry is accounted, not just undrawn
    px = hud.make_px([f["poly"] for f in faces if f["mode"] != "skip"])
    arr = np.asarray(img.convert("RGB"), dtype=np.float32) / 255.0

    def at(x, y):
        cx, cy = px(x, y)
        return arr[int(cy), int(cx)]

    assert np.allclose(at(0.1, 0.1), [0, 0, 1], atol=0.02)     # nearer blue wins the overlap
    assert np.allclose(at(-0.1, -0.1), [1, 0, 0], atol=0.02)   # red where blue does not reach
    assert at(0.0, 0.32)[0] > 0.6                              # placeholder: light grey fill
    assert at(0.0, 0.22)[0] < 0.3                              # gap between faces: just the backdrop (skip faces never draw)


def test_compose_texture_face_samples_and_tints():
    tex = np.zeros((2, 2, 4), dtype=np.float32)
    tex[:] = [0.5, 0.25, 1.0, 1.0]
    sq = [[-0.1, -0.1], [0.1, -0.1], [0.1, 0.1], [-0.1, 0.1]]
    f = _face(1, 0, "texture", sq, z=0.0, rgba=(1, 1, 1, 0.5), uv=[[0, 0], [1, 0], [1, 1], [0, 1]], tex="t.png")
    man = {"faces": [f], "prim_count": 1, "debug": False, "attachment_point": "HUDCenter"}
    img, counts = hud.compose(man, lambda p: tex)
    assert counts["drawn"] == 1
    px = hud.make_px([sq])
    cx, cy = px(0.0, 0.0)
    got = np.asarray(img.convert("RGB"), dtype=np.float32)[int(cy), int(cx)] / 255.0
    want = np.array([0.5, 0.25, 1.0]) * 0.5 + np.array([0.185, 0.185, 0.185]) * 0.5   # 50% over the backdrop
    assert np.allclose(got, want, atol=0.04)


def test_compose_failed_texture_becomes_placeholder():
    sq = [[-0.1, -0.1], [0.1, -0.1], [0.1, 0.1], [-0.1, 0.1]]
    f = _face(1, 0, "texture", sq, z=0.0, uv=[[0, 0], [1, 0], [1, 1], [0, 1]], tex="gone.png")
    man = {"faces": [f], "prim_count": 1, "debug": False, "attachment_point": "HUDCenter"}
    img, counts = hud.compose(man, lambda p: None)   # loader cannot produce it
    assert counts == {"drawn": 0, "placeholders": 1, "skipped": 0}
    assert f["mode"] == "placeholder" and f["reason"] == "texture unreadable"
