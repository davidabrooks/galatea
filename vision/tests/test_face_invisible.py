"""2026-12-01: fully transparent faces (face colour alpha 0, the SL transparent texture, or a
texture whose max texel alpha is ~0) must be skipped so the renderer matches what people see
(Xaara Sky Classroom Cushion drew as a thin white disc). render_mesh.py needs bpy, so the
pure function is lifted out of the source."""
import ast
import pathlib

SRC = pathlib.Path(__file__).resolve().parents[1] / "cloud-render" / "render_mesh.py"


def load_face_invisible():
    tree = ast.parse(SRC.read_text())
    body = [n for n in tree.body if isinstance(n, (ast.FunctionDef, ast.Assign, ast.AnnAssign))
            and ((isinstance(n, ast.FunctionDef) and n.name == "face_invisible")
                 or (isinstance(n, ast.Assign) and any(getattr(t, "id", None) in ("TRANSPARENT_TEX", "INVISIBLE_A") for t in n.targets))
                 or (isinstance(n, ast.AnnAssign) and getattr(getattr(n, "target", None), "id", None) in ("TRANSPARENT_TEX", "INVISIBLE_A")))]
    ns = {}
    exec(compile(ast.Module(body, []), "render_mesh", "exec"), ns)
    return ns


def test_face_invisible_skips_transparent_colour_texture_and_blank_texels():
    ns = load_face_invisible()
    fn = ns["face_invisible"]
    tid = ns["TRANSPARENT_TEX"]
    assert fn((1, 1, 1, 0)) is True
    assert fn((1, 1, 1, 0.02)) is True
    assert fn((1, 1, 1, 1)) is False
    assert fn((1, 1, 1, 1), amax=0.0) is True
    assert fn((1, 1, 1, 1), amax=0.02) is True
    assert fn((1, 1, 1, 1), amax=1.0) is False
    assert fn((1, 1, 1, 1), amax=None) is False  # unknown texture: do not assume invisible
    assert fn((1, 1, 1, 1), tex_id=tid) is True
    assert fn((1, 1, 1, 1), tex_id=tid[:8]) is True
    assert fn((1, 1, 1, 1), tex_id="bake:" + tid) is True
    assert fn((0.8, 0.8, 0.8, 1), tex_id="some-other-texture") is False


def test_render_mesh_build_calls_face_invisible():
    src = SRC.read_text()
    assert "def face_invisible(" in src
    assert "if face_invisible(b.get(\"rgba\"), amax, b.get(\"tex\")): continue" in src
    assert "Xaara Sky Classroom Cushion" in src
