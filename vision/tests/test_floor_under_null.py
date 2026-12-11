"""2026-12-11 (task 4): the scene export writes an exact 0.0 coordinate as JSON null (yaw-only rotations are
[null, null, z, w] all through it). _floor_under unpacked world_pos and did arithmetic on it, so one offsim wave prim
with world_pos x exactly 0 crashed every hovercheck render in the Xaara sims with a TypeError and the C# side only
ever saw "0 of 3 readings". A null coordinate is 0.0, and the prim stays a floor candidate (it is a real surface)."""
import os, sys

HERE = os.path.dirname(os.path.abspath(__file__)); VIS = os.path.join(HERE, "..")
sys.path.insert(0, VIS)
import look_scope as L

# the prim from the 2026-12-11 11:20 Xaara Artisan Park export (also named "Naima Oceanic Wave huge Shape 1 type Offsim 170x170x1")
WAVE = {"name": "Object", "pcode": 9, "parentid": 0, "scale": [170, 170, 1], "world_pos": [None, 304.82, 20.10]}
ME = [46.09, 238.93, 22.14]

def test_null_world_pos_x_is_zero_and_the_prim_stays_a_floor():
    p = dict(WAVE)
    assert L._floor_under([p], ME, set()) == [p]   # bounding sphere (r ~120 m) covers her xy, centre below her: kept, no TypeError

def test_a_null_in_me_is_zero_too():
    p = dict(WAVE)
    assert L._floor_under([p], [None, 238.93, 22.14], set()) == [p]

def test_a_null_in_scale_is_zero_too():
    p = dict(WAVE, scale=[170, None, 1])
    assert L._floor_under([p], ME, set()) == [p]   # r ~85 m still covers her xy

def test_the_scope_filter_path_survives_the_wave_prim():
    b = lambda n: list(n.to_bytes(4, "big"))
    prim = dict(WAVE, localid=b(7), parentid=b(0))
    doc = {"me": {"pos": list(ME), "sitting_on": 0}, "agent_id": "me-agent", "prims": [prim], "avatars": []}
    d, info = L.filter_scene(doc, L.parse_options(["--scope=none"])[1])
    assert info["kept_floor"] == 1 and len(d["prims"]) == 1

# ---- the same trap in the other readers (task 4 section C): a null coordinate written into a mesher arg used to
# come out as the literal text "None", and the arithmetic readers crashed like _floor_under did -------------------
def test_nearby_mesher_args_write_a_null_coordinate_as_0():
    assert L.nearby_mesher_args("d", [None, 238.93, 22.14])[3] == "0,238.93,22.14"

def test_look_readers_survive_null_coordinates():
    import types
    sys.modules.setdefault("handler", types.ModuleType("handler")); sys.modules.setdefault("make_job", types.ModuleType("make_job"))
    import look
    doc = {"prims": [{"particles": {"any": 1}, "world_pos": [None, 304.82, 20.10]}]}
    assert len(look.particle_sources(doc, ME, 200)) == 1   # the distance sum used to die on None - float
    assert look.mesher_args("d", "around", [None, 2, 3], False)[3] == "0,2,3"
