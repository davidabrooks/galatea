#!/usr/bin/env python3
"""`look` for the text client: a `scene export` dir -> mesh (scene-mesher) -> CPU Cycles render(s) of what's around her.
usage: look.py <export dir> {view|self|around|at} [target name] [--fast] [--far] [--views=front,back,left,right,<deg>|all]
             [--hd[=landscape|portrait]]
  --sky=<preset>  (with --hd) override the shared environment: default, midday, sunrise, sunset, midnight, night, foggy
  --hd    4K photo for David (not her quick vision look): 3840x2160 (portrait 2160x3840; self defaults to portrait),
          always in the real scene (self too: framed on her whole body from in front, no studio backdrop), with
          terrain, water and the export's sky/sun (96 m backdrop when the export reaches it), adaptive sampling +
          OpenImageDenoise, full-res textures and bakes (~5 min on 8 CPUs for a furnished room). Firestorm-tonemapped PNG + quality-95 JPG, and the HDR masters (32-bit OpenEXR + Radiance .hdr) in GT_PHOTO_OUT (/workspace/secondlife/photos), photo-<stamp>-<mode>.png/.jpg
  view    over her shoulder, along her facing        around  4 views (front, left, back, right)
  self    her face + full body, the body in the real  at X    from beside her head toward avatar/object X
          scene: floor under her, red floor-height line, low level camera (the client's GT_HOVER_CHECK env adds her real hover)
  --views (self) only the full body, from each listed side / angle (degrees counter-clockwise from her front: 90 = her
          left, 180 = her back); all = front, back, left, right. One image per view: ...-self-body-<side|NNdeg>.jpg
  --headshot (self --hd) head and shoulders from in front at a portrait lens (28 deg vertical; --fov overrides) instead of the whole body;
          2048x2048 square by default (--hd=landscape keeps 16:9), brighter avatar-only key light (render_mesh HEADSHOT_KEY)
  --far   also the backdrop (scenery 30-96 m at a screen-size LOD, region terrain, water, sky gradient; needs a 96 m
          export). Off by default (David 2026-10-04: her renders are for her own needs, speed first): near scene only.
Prints one image path per line (then a JSON summary line). Read-only: never talks to SL; only CDN asset GETs.
Needs: dotnet + SCENE_MESHER (built scene-mesher), BLENDER, the imgvenv python (imagecodecs, pillow).
"""
import glob, json, os, re, shutil, subprocess, sys, time
HERE = os.path.dirname(os.path.abspath(__file__)); sys.path.insert(0, f"{HERE}/cloud-render")
os.environ.setdefault("GT_MAX_TEXTURES", "4000")  # Warehouse 21 crowd: ~3200 scene + avatar textures (3000 dropped ~200 far ones); disk-cached after the first look
os.environ.setdefault("GT_TEX_WORKERS", "24")  # local disk cache; parallel CDN GETs (crowd looks were ~50 s at 8)
import layers  # layered photo hd (crowds)
import look_scope  # `look self` scope / floor / small options (pure)
import handler, llsky, make_job  # texture fetch (CDN, capped) + bake decode / region sky: same code as the Runpod path

MESHER = os.environ.get("SCENE_MESHER", "/home/box/tools/scene-mesher/SceneMesher.dll")
# the text client's supervisor may not have dotnet on PATH (2026-10-04: "nice: 'dotnet': No such file"); DOTNET_ROOT is set
DOTNET = shutil.which("dotnet") or os.path.join(os.environ.get("DOTNET_ROOT", "/home/box/.dotnet"), "dotnet")
BLENDER = os.environ.get("BLENDER", "/home/box/tools/blender-4.5.17-linux-x64/blender")
OUT = os.environ.get("GT_LOOK_OUT", "/workspace/secondlife/vision/look")
WORK = os.environ.get("GT_LOOK_WORK", "/workspace/secondlife/vision/look-work")  # tex/ doubles as the CDN texture cache
VIEWS = {"view": "eye", "around": "eye;eye:90;eye:180;eye:-90"}
PHOTO_OUT = os.environ.get("GT_PHOTO_OUT", "/workspace/secondlife/photos")
# square: the headshot portrait (2026-10-21 David: profile pictures, 2048x2048 = Second Life's largest texture)
HD_RES = {"landscape": "3840x2160", "portrait": "2160x3840", "square": "2048x2048"}
if os.environ.get("GT_HD_RES"):   # test hook: a smaller "HD" frame (WxH, landscape; portrait is transposed; square = HxH)
    _w, _h = os.environ["GT_HD_RES"].split("x"); HD_RES = {"landscape": f"{_w}x{_h}", "portrait": f"{_h}x{_w}", "square": f"{_h}x{_h}"}

# render profiles = David's Firestorm graphics presets (2026-10-13). highplus = his photo preset "High+" (screenshots):
# textures max 2048, tonemap ACES mix 0.0, CAS sharpening 0.4, exposure 1.0, draw distance 128, LOD volume 2.0 / avatar 1.0 /
# terrain 2.0. ultra = Firestorm featuretable "list Ultra": mix 0.7, sharpening 0.4, textures 2048, draw 256, LOD volume 3.0.
# Cycles path-traces AO / shadows / reflections itself; attached (face) lights are never rendered (matches his OFF)
# SSAO = Firestorm defaults (settings.xml): RenderSSAOEffect 0.8 on the ambient only; radius RenderSSAOScale 500 px at
# 1 m depth (aoUtil.glsl: min(scale / depth, RenderSSAOMaxScale 200) px) = ~0.53 m in the world at 1080 p, 60 deg FOV.
# PR #169's 1.0 out to 2 m blacked out the floor under the porch chairs (David 2026-10-13 23:35).
PROFILES = {
    "highplus": {"GT_TEX_CAP_AVATAR": "2048", "GT_TEX_CAP_SCENE": "2048", "GT_TONEMAP_MIX": "0.0", "GT_TONEMAP_TYPE": "1",
                 "GT_SHARPEN": "0.4", "GT_FS_EXPOSURE": "1.0", "GT_GLOW_ITERATIONS": "2", "GT_GLOW_STRENGTH": "0.325", "GT_SSR": "0", "GT_SSAO": "0.8", "GT_SSAO_DIST": "0.53", "GT_SHADOW_ANGLE": "4", "GT_FULLBRIGHT": "1.0", "GT_LOD_FACTOR": "2", "GT_AVATAR_MAX": "16",
                 "GT_MIRRORS": "0", "GT_DOF": "0", "GT_SMAA": "1"},
    # 2026-10-14: David's own Firestorm "Ultra" (4 screenshots) = the photo hd DEFAULT. SSR on, mirrors on (2048, update
    # Ultra), DOF on (f/9, 50 mm, FOV 60, quality 0.7), ACES with mix 0.0, CAS 0.4, SMAA Ultra, LOD objects 3 / terrain 2,
    # sky 128, draw 256, 16 non-impostor avatars, max complexity 350,000
    "ultra": {"GT_TEX_CAP_AVATAR": "2048", "GT_TEX_CAP_SCENE": "2048", "GT_TONEMAP_MIX": "0.0", "GT_TONEMAP_TYPE": "1",
              "GT_SHARPEN": "0.4", "GT_FS_EXPOSURE": "1.0", "GT_GLOW_ITERATIONS": "2", "GT_GLOW_STRENGTH": "0.325", "GT_SSR": "1", "GT_SSAO": "0.8", "GT_SSAO_DIST": "0.53", "GT_SHADOW_ANGLE": "4", "GT_FULLBRIGHT": "1.0", "GT_LOD_FACTOR": "3", "GT_AVATAR_MAX": "16",
              "GT_MIRRORS": "1", "GT_MIRROR_RES": "2048", "GT_DOF": "1", "GT_DOF_FNUMBER": "9.0", "GT_DOF_FOCAL": "50", "GT_DOF_FOV": "60",
              "GT_DOF_QUALITY": "0.7", "GT_DOF_MAX_COF": "10", "GT_SMAA": "1", "GT_AVATAR_COMPLEXITY": "350000"},
}
DEFAULT_PROFILE = "ultra"
# `photo hd ... nossr nomirrors nodof nosmaa nosharpen noaces noimpostors` (look.py --no=ssr,dof,...)
OPT_OUTS = {"ssr": {"GT_SSR": "0"}, "mirrors": {"GT_MIRRORS": "0"}, "dof": {"GT_DOF": "0"}, "smaa": {"GT_SMAA": "0"},
            "sharpen": {"GT_SHARPEN": "0"}, "aces": {"GT_TONEMAP_MIX": "0.0"}, "impostors": {"GT_AVATAR_MAX": "0"}}

HD_FOV_DEG = 60   # 2026-10-14 David: Firestorm's default camera view angle (CameraAngle 1.047 rad, vertical)

def hd_settings(arg, mode, profile=DEFAULT_PROFILE, no=()):
    """--hd[=landscape|portrait] -> (orientation, env for the HD render) or (None, {}) when absent. Quality knobs only:
    her normal looks never pass --hd, so they keep their small, fast settings."""
    if arg is None: return None, {}
    o = (arg or ("portrait" if mode == "self" else "landscape")).lower()
    if o not in HD_RES: raise ValueError(f"unknown photo preset '{arg}' (landscape or portrait)")
    if profile not in PROFILES: raise ValueError(f"unknown render profile '{profile}' ({' or '.join(PROFILES)})")
    bad = [x for x in no if x not in OPT_OUTS]
    if bad: raise ValueError(f"unknown opt-out '{bad[0]}' ({', '.join(OPT_OUTS)})")
    off = {k: v for x in no for k, v in OPT_OUTS[x].items()}
    return o, {"GT_HD": "1", "GT_RES": HD_RES[o], "GT_SAMPLES": os.environ.get("GT_HD_SAMPLES", "24"), "GT_DENOISE": "1",
               "GT_STUDIO_SHADOW": "1", "GT_HD_PROFILE": profile,
               "GT_HD_FOV": os.environ.get("GT_HD_FOV", str(HD_FOV_DEG)), **PROFILES[profile], **off}

def retry_env(rc, hd, attempt=1):
    """env for the next Blender attempt after a signal death (rc < 0). 2026-10-13 20:05 / 2026-10-14 12:50: HD renders
    killed at ~7 GB (OOM / memory guard) and the identical rerun needed the same memory. Like the viewer under low
    memory (sDesiredDiscardBias), retry with a higher texture discard bias (1 = every scene texture half its edge),
    a smaller texture budget, Cycles' texture limit and smaller tiles; a plain crash (segfault) just reruns"""
    if hd and rc == -9:
        bias = max(2.0, float(os.environ.get("GT_TEX_BIAS", "0") or 0) + 1.0)
        budget = float(os.environ.get("GT_TEX_BUDGET_MB", "3000") or 3000) * 0.5
        bands = max(int(os.environ.get("GT_HD_BANDS", "1") or 1), 1) * 2   # 2026-10-19: OIDN's whole-band spike shrinks too
        return {"GT_TEX_LIMIT": "1024", "GT_TILE": "512" if attempt == 1 else "256", "GT_HD_BANDS": str(min(8, bands)), "GT_BVH_COMPACT": "1",
                "GT_TEX_BIAS": f"{bias:g}", "GT_TEX_BUDGET_MB": f"{max(600, budget):.0f}"}
    return {}

HD_OVERHEAD_MB = 3200   # Blender + geometry + BVH + film/tiles + float32 post at 3840x2160, measured 2026-10-14 (below)
HD_TEX_RATIO = 0.5      # peak MB per MB of handler.tex_mem_mb's estimate, measured 0.41-0.43 (+ margin)

def tex_budget_mb(avail_mb, floor_mb=None, base_mb=HD_OVERHEAD_MB, tex_ratio=HD_TEX_RATIO, geom_mb=0):
    """Texture budget (in handler.tex_mem_mb's estimate units) for an HD render so the FIRST attempt fits what the box
    has free now. 2026-10-14 measurement, look-work Peronaut scene (1.02 M tris, 4K, Ultra), peak RSS of Blender:
    no textures 2.8 GB; estimate 1.84 GB -> 3.6 GB; estimate 3.33 GB -> 4.2 GB (Cycles packs textures at render, so
    the estimate's 2x copy is mostly not live at the peak). Room = free - guard floor - overhead; 600..6000 MB"""
    floor_mb = int(os.environ.get("GT_MEM_FLOOR_MB", "1500")) if floor_mb is None else floor_mb
    if avail_mb is None: return 3000
    # geom_mb (2026-10-19): geometry beyond the 1 M-triangle scene HD_OVERHEAD_MB was measured on (a 3.8 M-triangle club
    # world peaked 6.5 GB at 4K with a 6000 MB budget, ~2.5 GB from the guard floor): it comes out of the texture room
    return int(min(6000, max(600, (avail_mb - floor_mb - base_mb - geom_mb) / tex_ratio)))

def hd_geom_mb(batches, layered):
    """MB of mesh beyond HD_OVERHEAD_MB's 1 M-vertex reference scene that one HD Blender process carries (layered: world + her)"""
    v = layers.world_verts(batches) + (0 if layered else layers.others_verts(batches))
    return max(0, (v - 1_000_000) * layers.BYTES_PER_VERTEX / 2 ** 20)

def hd_bands(avail_mb, floor_mb=None):
    """Denoise bands for a 4K HD render (render_mesh GT_HD_BANDS): Cycles' whole-frame OIDN pass at the end is the peak.
    2026-10-14 Peronaut 4K Ultra: 1 band 6.5 GB peak, 3 bands 5.8 GB. Bands only when the box is tight."""
    floor_mb = int(os.environ.get("GT_MEM_FLOOR_MB", "1500")) if floor_mb is None else floor_mb
    if avail_mb is None: return 2
    room = avail_mb - floor_mb
    return 1 if room >= 7500 else 2 if room >= 6000 else 3

def read_mem_available():
    try:
        with open("/proc/meminfo") as f: return mem_available_mb(f.read())
    except OSError: return None

def env_for(doc, hd, sky=None):
    """mesh.json env: photo hd -> the shared EEP environment (sky None/"shared") or a named preset (llsky.photo_env;
    ValueError for an unknown name); her quick looks -> None: render_mesh's fixed neutral lighting, no EEP at all"""
    if not hd: return None
    return llsky.photo_env(doc, sky)

SIDES = ("front", "back", "left", "right")
VIEW_WORDS = {"side": "left", "contact": "feet"}   # aliases
def body_views(arg):
    """--views=back,left,45 / all -> GT_BODY_VIEWS for the self body render ("" = the single front view, unchanged).
    A side name or degrees around her vertical axis, counter-clockwise from her front (90 = her left, 180 = her back)."""
    v = (arg or "").strip().lower()
    if not v: return ""
    out = []
    for p in (SIDES if v == "all" else [p.strip() for p in v.split(",") if p.strip()]):
        q = p[:-3] if p.endswith("deg") else p
        q = VIEW_WORDS.get(q, q)
        if q not in SIDES and q != "feet":
            try: d = float(q)
            except ValueError: d = None
            if d is None or d != d or abs(d) > 360: raise ValueError(f"unknown view '{p}' (front, back, left, right, feet, all, or degrees -360..360)")
            q = f"{d:g}"
        out.append(q)
    return ";".join(dict.fromkeys(out))

# SL's default terrain (llviewerregion / LLVLComposition): dirt, grass, mountain, rock; start 10 m, range 60 m
SL_TERRAIN_DEFAULT = {"detail": ["0bc58228-74a0-7e83-89bc-5c23464bcec5", "63338ede-0037-c4fd-855b-015d77112fc8",
                                 "303cd381-8560-7579-23f1-f0a880799740", "53a2f406-4895-1d13-d541-d2e3b86bc19c"],
                      "start": [10.0] * 4, "range": [60.0] * 4}

def terrain_composition(doc, texdir, fetch=None):
    """photo hd: each region's terrain detail textures + blend heights (scene.json terrain_composition, exports
    2026-10-13+; older exports: SL's defaults for her region), with the fetched texture path per layer (None = colour)"""
    fetch = fetch or (lambda u: handler.fetch_tex(u, texdir, 1024)[1])
    comps = [dict(c) for c in doc.get("terrain_composition") or []] or [{**SL_TERRAIN_DEFAULT, "region": doc.get("region", ""), "offset": [0, 0, 0], "default": True}]
    for c in comps:
        c["offset"] = [v or 0 for v in (c.get("offset") or [0, 0, 0])]
        # OSD JSON writes 0 as null: a region whose corner start height / range is 0 exported [null, ...] (2026-10-13
        # render_mesh terrain_layers TypeError). Nulls -> 0; a missing/short list -> SL's default
        for k in ("start", "range"):
            v = c.get(k)
            c[k] = [x or 0.0 for x in v] if isinstance(v, list) and len(v) == 4 else list(SL_TERRAIN_DEFAULT[k])
        ok = [u for u in c.get("detail") or [] if u and u != "00000000-0000-0000-0000-000000000000"]
        if len(ok) < 4: c.update({k: v for k, v in SL_TERRAIN_DEFAULT.items() if k == "detail"}); c["default"] = True
        c["paths"] = []
        for u in c["detail"]:
            try: c["paths"].append(fetch(u))
            except Exception: c["paths"].append(None)
    return comps

def particle_sources(doc, me, radius):
    """photo hd: the export's running particle systems on world prims within the export radius -> [{pos, ps}]
    (attachments' particles: no world position in the export yet)"""
    out = []
    for p in doc.get("prims", []):
        ps = p.get("particles"); wp = p.get("world_pos")
        if ps and wp and sum(((a or 0) - (b or 0)) ** 2 for a, b in zip(wp, me)) <= radius ** 2: out.append({"pos": wp, "ps": ps})   # export nulls are 0
    return out

def oxipng_cmd(path, zopfli=False):
    """lossless max optimisation, metadata stripped (4K porch photo: 6.9 MB -> 6.1 MB in ~25 s; zopfli 6.04 MB but ~8 min)"""
    exe = shutil.which("oxipng") or next((x for x in ("/home/box/tools/bin/oxipng",) if os.path.exists(x)), None)
    if not exe: return None
    return [exe, "-q", "-o", os.environ.get("GT_PNG_OPT", "2"), "--strip", "all"] + (["--zopfli"] if zopfli else []) + [path]

def optimize_png(path):
    """oxipng (lossless; level GT_PNG_OPT, default 2) on the render's PNG, which is 16-bit RGB (~30 MB at 4K: oxipng gains only a few percent); -> 'before -> after bytes' (unchanged when oxipng is missing)"""
    from PIL import Image
    before = os.path.getsize(path)
    with Image.open(path) as im:
        if im.mode != "RGB": im.convert("RGB").save(path)
    cmd = oxipng_cmd(path, os.environ.get("GT_PNG_ZOPFLI") == "1")
    if cmd:
        try:
            r_ = run_child(cmd, timeout=1800)
            if r_.returncode: raise RuntimeError(f"exit {r_.returncode}")
        except Exception as e: return f"oxipng failed ({e}), {before} bytes"
    return f"{before} -> {os.path.getsize(path)} bytes" + ("" if cmd else " (no oxipng)")

def projector_textures(meta):
    """distinct projector texture ids of mesh.json lights"""
    return sorted({l["proj"]["tex"] for l in meta.get("lights", []) if l.get("proj") and l["proj"].get("tex")})

def lod_args(env):
    """profile LOD factor / non-impostor avatar limit -> scene-mesher flags (none outside HD profiles)"""
    out = []
    if env.get("GT_LOD_FACTOR"): out.append(f"--lod-factor={float(env['GT_LOD_FACTOR']):g}")
    if env.get("GT_AVATAR_MAX"): out.append(f"--avatar-max={int(env['GT_AVATAR_MAX'])}")
    return out

def mesher_args(d, mode, me, far, radius=96):
    """far: everything to the export radius (photo hd: the profile's draw distance, 96-256 m), full LOD inside 30 m"""
    return [d, "12", "avatar"] if mode == "self" else [d, "12", "all", ",".join(str(v or 0) for v in me)] + ([str(int(max(96, radius or 96))), "--far=30"] if far else ["30", "--roots=32"])

def mesh_under_roof(meta, binpath, height=80.0):
    """render_mesh.under_roof on the mesher output, before Blender: any non-avatar triangle straight above her head (agent
    position + 1.8 m) within `height` m"""
    import numpy as np
    x, y, z = meta["me"][0], meta["me"][1], meta["me"][2] + 1.8
    buf = open(binpath, "rb").read()
    for b in meta["batches"]:
        if str(b.get("group", "")).startswith("avatar") or not b.get("ni"): continue
        nv, ni, o = b["nv"], b["ni"], b["offset"]
        P = np.frombuffer(buf, np.float32, nv * 3, o).reshape(-1, 3); I = np.frombuffer(buf, np.uint32, ni, o + nv * 32).reshape(-1, 3)
        if P[:, 2].max() < z or P[:, 0].min() > x or P[:, 0].max() < x or P[:, 1].min() > y or P[:, 1].max() < y: continue
        A, B, C = P[I[:, 0]], P[I[:, 1]], P[I[:, 2]]
        d = (B[:, 0] - A[:, 0]) * (C[:, 1] - A[:, 1]) - (C[:, 0] - A[:, 0]) * (B[:, 1] - A[:, 1]); ok = np.abs(d) > 1e-12
        u = ((x - A[:, 0]) * (C[:, 1] - A[:, 1]) - (C[:, 0] - A[:, 0]) * (y - A[:, 1])) / np.where(ok, d, 1)
        v = ((B[:, 0] - A[:, 0]) * (y - A[:, 1]) - (x - A[:, 0]) * (B[:, 1] - A[:, 1])) / np.where(ok, d, 1)
        hz = A[:, 2] + u * (B[:, 2] - A[:, 2]) + v * (C[:, 2] - A[:, 2])
        if np.any(ok & (u >= 0) & (v >= 0) & (u + v <= 1) & (hz > z) & (hz < z + height)): return True
    return False

HOVERCHECK_EXPOSURE = -1.5   # stops: = render_mesh.QUICK_EXPOSURE

def hovercheck_exposure():
    """GT_EXPOSURE for the hover / seat check when the caller sets none. 2026-11-03 Lalou sofa: it was pinned to "0", which beat the
    quick-look default of -1.5 (David Oct 14: "way too bright") because an explicit GT_EXPOSURE always wins in render_mesh.view_exposure,
    so every seat close-up rendered 1.5 stops hot and the quality gate refused it (36 % / 53 % blown out)."""
    return f"{HOVERCHECK_EXPOSURE:g}"

def golden_hour_env(doc, env, portrait, sky):
    """2026-10-21 David's beach portrait exported after sunset: an outdoor photo hd portrait (self) with the sun below the horizon and
    no named sky gets golden hour instead of night: the `sunset` preset, its sun turned to the export's sun azimuth. None when it
    doesn't apply (the caller also checks she is not under a roof: mesh_under_roof).
    A usable shared day cycle (source=shared, from look ... env) is kept as-is: HD photos use the sim's entire shared environment."""
    if not (portrait and env and not sky and env.get("sun_dir") and env["sun_dir"][2] < 0): return None
    if env.get("source") == "shared": return None
    import math
    g = llsky.preset_env("sunset", doc); sd = g["sun_dir"]; alt = math.asin(max(-1.0, min(1.0, sd[2])))
    az = math.atan2(env["sun_dir"][1], env["sun_dir"][0])
    g["sun_dir"] = [math.cos(az) * math.cos(alt), math.sin(az) * math.cos(alt), math.sin(alt)]
    if g.get("moon_dir"): g["moon_dir"] = [-v for v in g["sun_dir"]]
    g["source"] = "golden-hour:" + str(env.get("source") or "shared")
    return g

def mesher_env(base):
    """The text client runs under a 512 MB .NET heap cap (DOTNET_GCHeapHardLimit) and look.py inherits it; a crowd mesh
    needs ~2 GB (Warehouse 21, ~50 avatars: out of memory at 512 MB and 1.5 GB, ok at 2 GB). Give the mesher its own 3 GB cap."""
    env = dict(base)
    env["DOTNET_GCHeapHardLimit"] = os.environ.get("GT_MESHER_HEAP", "0xC0000000")
    env["DOTNET_gcServer"] = "0"
    return env

def mem_available_mb(meminfo_text):
    """MemAvailable from /proc/meminfo text, MB (None if absent)."""
    for l in (meminfo_text or "").splitlines():
        if l.startswith("MemAvailable:"):
            try: return int(l.split()[1]) // 1024
            except (IndexError, ValueError): return None
    return None

def mem_pause_action(avail_mb, floor_mb, hard_mb, paused, paused_for_s, pause_max_s, margin_mb=None):
    """Pure: None / "pause" / "resume" / "kill" for the memory guard (see run_mem_guarded)"""
    margin_mb = int(os.environ.get("GT_MEM_RESUME_MARGIN_MB", "500")) if margin_mb is None else margin_mb
    if avail_mb is None or floor_mb <= 0: return "resume" if paused else None
    if avail_mb < hard_mb or (paused and paused_for_s > pause_max_s and avail_mb < floor_mb): return "kill"
    if paused: return "resume" if avail_mb >= floor_mb + margin_mb else None
    return "pause" if avail_mb < floor_mb else None

def mem_guard_trip(avail_mb, floor_mb):
    """Pure: kill the render now? (avail unknown -> no)"""
    return avail_mb is not None and floor_mb > 0 and avail_mb < floor_mb

# Cancelling a photo must stop every render process (2026-10-14 12:2x: a "stopped" photo kept two Blenders running,
# which ate the box's memory and froze the client). Children die with look.py (PR_SET_PDEATHSIG, even on SIGKILL),
# run in their own process group, and SIGTERM / SIGINT / SIGHUP to look.py kill those groups before it exits.
_CHILDREN = set()

def _child_preexec():
    os.setsid()
    try:
        import ctypes, signal
        ctypes.CDLL("libc.so.6", use_errno=True).prctl(1, signal.SIGKILL)   # PR_SET_PDEATHSIG
    except Exception: pass

def kill_children():
    """SIGKILL every running render child's process group (pure bookkeeping otherwise); returns how many"""
    import signal
    n = 0
    for p in list(_CHILDREN):
        if p.poll() is None:
            try: os.killpg(p.pid, signal.SIGKILL); n += 1
            except OSError:
                try: p.kill(); n += 1
                except OSError: pass
        _CHILDREN.discard(p)
    return n

def install_cancel_handlers():
    import signal
    def on_sig(signum, frame):
        n = kill_children()
        print(f"cancelled (signal {signum}): killed {n} render process group(s)", file=sys.stderr)
        os._exit(128 + signum)
    for s_ in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP): signal.signal(s_, on_sig)

def run_child(cmd, env=None, timeout=None):
    """subprocess.run(capture_output, text) for a render-stage child that cancel kills too"""
    p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, env=env, preexec_fn=_child_preexec)
    _CHILDREN.add(p)
    try: out, err = p.communicate(timeout=timeout)
    except subprocess.TimeoutExpired:
        kill_children(); out, err = p.communicate(); raise
    finally: _CHILDREN.discard(p)
    return subprocess.CompletedProcess(cmd, p.returncode, out, err)

def run_mem_guarded(cmd, env, floor_mb=None, poll_s=0.5):
    """subprocess.run(capture_output, text) that SIGKILLs the render itself when the box's MemAvailable drops under
    floor_mb (GT_MEM_FLOOR_MB, default 1500). 2026-10-14: two Blender HD renders drove the whole box into the kernel
    OOM killer (12:24:54, 12:25:28 PT); the memory stall froze the text client's UDP reads and David's nearby chat
    line was dropped by the kernel. Killing early keeps the box responsive; returncode -9 takes the lighter retry."""
    import signal, tempfile, threading
    floor_mb = int(os.environ.get("GT_MEM_FLOOR_MB", "1500")) if floor_mb is None else floor_mb
    with tempfile.TemporaryFile("w+") as fo, tempfile.TemporaryFile("w+") as fe:
        p = subprocess.Popen(cmd, stdout=fo, stderr=fe, text=True, env=env, preexec_fn=_child_preexec)
        _CHILDREN.add(p)
        tripped = None; peak_mb = 0; peak_anon = 0
        # 2026-10-19: other agents' builds on the shared box dipped MemAvailable under the floor for minutes and three 50-min 4K
        # passes were killed at a 4.8 GB peak. Now the render is first PAUSED (SIGSTOP: it stops growing) and resumed once the box
        # has floor + GT_MEM_RESUME_MARGIN_MB again; killed only under GT_MEM_HARD_FLOOR_MB or after GT_MEM_PAUSE_MAX_S paused
        hard_mb = int(os.environ.get("GT_MEM_HARD_FLOOR_MB", str(max(0, floor_mb // 2))))
        pause_max = float(os.environ.get("GT_MEM_PAUSE_MAX_S", "1200")); paused_at = None; paused_s = 0.0; pauses = 0
        hd_pause = (env or {}).get("GT_HD") == "1" and os.environ.get("GT_MEM_PAUSE", "1") != "0"
        while p.poll() is None:
            try:
                with open("/proc/meminfo") as f: avail = mem_available_mb(f.read())
            except OSError: avail = None
            try:   # the render's own peak resident memory (VmRSS polled; the process is gone by the time VmHWM could be read)
                with open(f"/proc/{p.pid}/status") as f:
                    for l_ in f:
                        if l_.startswith("VmRSS:"): peak_mb = max(peak_mb, int(l_.split()[1]) // 1024)
                        elif l_.startswith("RssAnon:"): peak_anon = max(peak_anon, int(l_.split()[1]) // 1024); break
            except (OSError, ValueError): pass
            act = (mem_pause_action(avail, floor_mb, hard_mb, paused_at is not None, (time.time() - paused_at) if paused_at else 0, pause_max)
                   if hd_pause else ("kill" if mem_guard_trip(avail, floor_mb) else None))   # quick looks: the old kill
            if act == "pause":
                try: os.killpg(p.pid, signal.SIGSTOP); paused_at = time.time(); pauses += 1
                except OSError: pass
                print(f"memory guard: MemAvailable {avail} MB < {floor_mb} MB: render paused until memory frees", file=sys.stderr)
            elif act == "resume":
                try: os.killpg(p.pid, signal.SIGCONT)
                except OSError: pass
                paused_s += time.time() - paused_at; paused_at = None
                print(f"memory guard: MemAvailable {avail} MB: render resumed", file=sys.stderr)
            elif act == "kill":
                tripped = avail
                try: os.killpg(p.pid, signal.SIGKILL)
                except OSError:
                    try: p.send_signal(signal.SIGKILL)
                    except OSError: pass
                try: os.killpg(p.pid, signal.SIGCONT)
                except OSError: pass
                p.wait(); break
            time.sleep(poll_s)
        _CHILDREN.discard(p)
        fo.seek(0); fe.seek(0); out, err = fo.read(), fe.read()
    if tripped is not None:
        err += f"\nGT: memory guard: box MemAvailable {tripped} MB < {floor_mb} MB, render killed to keep the box responsive"
        print(f"memory guard: MemAvailable {tripped} MB < {floor_mb} MB: render killed", file=sys.stderr)
    cp = subprocess.CompletedProcess(cmd, p.returncode, out, err); cp.peak_mb = peak_mb; cp.peak_anon_mb = peak_anon; cp.paused_s = round(paused_s, 1); cp.pauses = pauses
    if pauses: print(f"memory guard: paused {pauses}x, {cp.paused_s} s in all", file=sys.stderr)
    return cp

def mesher_error(text):
    """The exception line itself (a .NET trace's tail is just Parallel.ForEach frames), then the tail."""
    lines = [l.strip() for l in (text or "").splitlines() if l.strip()]
    exc = next((l for l in lines if "Exception" in l and not l.startswith("at ")), "")
    return ((exc[:300] + " | ") if exc else "") + (text or "")[-300:]

def mesher_oom(r):
    """Pure: did the mesher die of memory? (a .NET OutOfMemoryException / 'Out of memory.' crash, or the OOM killer's SIGKILL)"""
    text = (r.stderr or "") + (r.stdout or "")
    return bool(r.returncode) and (r.returncode in (-9, 137) or "OutOfMemory" in text or "Out of memory" in text)

def mesher_retry_args(args):
    """Pure: the mesher's args for the one retry after an out-of-memory crash: every avatar but the 4 nearest at the lowest LOD
    (--avatar-max=4). The mesher also degrades by itself under heap pressure; this is the backstop for a hard crash."""
    return [a for a in args if not a.startswith("--avatar-max=")] + ["--avatar-max=4"]

def run_mesher(run, args, env):
    """Run the mesher; on a memory crash retry once, one avatar at a time (GT_MESH_AVATARS=1) and with mesher_retry_args.
    Returns (CompletedProcess, retried)."""
    r = run(args, env)
    if not mesher_oom(r): return r, False
    print("scene-mesher ran out of memory; retrying once with fewer, simpler avatars", file=sys.stderr)
    return run(mesher_retry_args(args), dict(env, GT_MESH_AVATARS="1")), True

LAYER_STATS = []   # per pass: {"pass", "peak_mb", "seconds", ...} for the summary line

_RESUME_VOLATILE = ("GT_TEX_BIAS", "GT_TEX_BUDGET_MB", "GT_HD_BANDS", "GT_TILE", "GT_TEX_LIMIT", "GT_BVH_COMPACT", "GT_LAYER", "GT_LOOK_", "GT_MEM_")

def client_line(l):
    """Pure (tested): the render line look.py forwards on stdout for the client, else None. Gap lines lose their "GT: " prefix
    (PoseHover parses them bare); the furniture support line keeps it, because SeatAdjust.Parse matches "GT: furniture support:".
    2026-11-02: it was never forwarded, so every live seat adjust logged "the render printed no support line"."""
    if l.startswith(("GT: furniture support:", "GT: support quality:", "GT: part contact")): return l
    if l.startswith(("GT: hover check", "GT: contact close-up", "GT: seat contact")): return l[4:]
    return None

RESUME_CODE = [f"{HERE}/cloud-render/render_mesh.py", f"{HERE}/cloud-render/hdr_post.py", f"{HERE}/layers.py", os.path.abspath(__file__)]
_ENV_DEFAULT = re.compile(r"""os\.environ\.get\(\s*["'](GT_[A-Z0-9_]+)["']\s*,\s*["']([^"']*)["']""")

def effective_settings(env, files=None):
    """Resolved GT_ render settings: every `os.environ.get("GT_X", "default")` in the renderer code, with env's value when set,
    else the code default (2026-10-20: a changed code default, GT_AVATAR_KEY 25 -> 18, was invisible to an env-only key),
    plus any other GT_ value in env. Memory knobs a retry changes are left out (_RESUME_VOLATILE)."""
    eff = {}
    for f in (RESUME_CODE if files is None else files):
        try: src = open(f).read()
        except OSError: continue
        for k, d in _ENV_DEFAULT.findall(src): eff.setdefault(k, d)
    eff.update({k: v for k, v in env.items() if k.startswith("GT_")})
    return {k: v for k, v in sorted(eff.items()) if not k.startswith(_RESUME_VOLATILE)}

def code_hash(files=None):
    """sha1 over the renderer code that shapes a layered pass (render_mesh.py, hdr_post.py, layers.py, look.py)"""
    import hashlib
    h = hashlib.sha1()
    for f in (RESUME_CODE if files is None else files):
        try: h.update(open(f, "rb").read())
        except OSError: h.update(b"missing:" + f.encode())
    return h.hexdigest()

def layer_resume_key(meta, env, files=None):
    """Pure but for reading the code files: key of a layered photo for resuming = the meshed scene (groups + vertex counts + textures),
    its environment, the EFFECTIVE render settings (code defaults resolved with env) and a hash of the renderer code; any change to
    a default or to the code invalidates saved passes. The memory knobs a retry changes and per-pass ones are not part of it."""
    import hashlib
    sc = [(b.get("group"), b.get("nv"), b.get("tex")) for b in meta.get("batches", [])]
    return hashlib.sha1(json.dumps([effective_settings(env, files), code_hash(files), sc, meta.get("env")], sort_keys=True, default=str).encode()).hexdigest()

def render_layered(out, env, meta, refetch, avail_mb):
    """photo hd for a crowd that does not fit one Blender process: see vision/layers.py. Returns (files, hdr files, [seconds], build)"""
    import numpy as np, layers, hdr_post
    from PIL import Image
    t0 = time.time(); ldir = f"{WORK}/layers"; plan_path = f"{WORK}/layer-plan.json"
    # 2026-10-19 resume: finished passes (base, each batch) stay in layers/ with a .ok marker under a key of the scene + render
    # settings; a rerun of the same photo after a memory kill (or a cancelled/cut-off run) reuses them instead of starting over
    key = layer_resume_key(meta, env); kpath = f"{ldir}/resume-key.txt"
    try: same = open(kpath).read().strip() == key
    except OSError: same = False
    if not same or os.environ.get("GT_LAYER_RESUME", "1") == "0":
        shutil.rmtree(ldir, ignore_errors=True); os.makedirs(ldir); open(kpath, "w").write(key)
        try: os.remove(plan_path)
        except OSError: pass
    else: print("layers: resuming: finished passes from an earlier run of this photo are reused", file=sys.stderr)
    def run_pass(penv, label, retry_base=False):
        t = time.time(); r = None
        for attempt in range(3):
            if attempt:
                if r.returncode != -9 or not retry_base: break
                penv = {**penv, **retry_env(r.returncode, True, attempt)}
                os.environ["GT_TEX_BIAS"] = penv["GT_TEX_BIAS"]; os.environ["GT_TEX_BUDGET_MB"] = penv["GT_TEX_BUDGET_MB"]; refetch()
            r = run_mem_guarded(["nice", "-n", "10", BLENDER, "-b", "--factory-startup", "-noaudio", "-t", "0", "--python",
                                 f"{HERE}/cloud-render/render_mesh.py", "--", WORK, "scene", "CYCLES", out], penv)
            if r.returncode >= 0: break
        try: open(f"{ldir}/pass-{len(LAYER_STATS)}.log", "w").write(f"{label} exit {r.returncode}\n" + "\n".join(l for l in r.stdout.splitlines() if l.startswith("GT:"))[-20000:] + f"\n{r.stdout[-3000:]}\n--- stderr\n{r.stderr[-3000:]}")
        except OSError: pass
        LAYER_STATS.append({"pass": label, "peak_mb": getattr(r, "peak_mb", 0), "peak_anon_mb": getattr(r, "peak_anon_mb", 0), "seconds": round(time.time() - t, 1), "exit": r.returncode})
        print(f"layer pass {label}: peak {LAYER_STATS[-1]['peak_mb']} MB (anon {LAYER_STATS[-1]['peak_anon_mb']}), {LAYER_STATS[-1]['seconds']} s, exit {r.returncode}", file=sys.stderr)
        return r
    base_npy = f"{ldir}/base.npy"
    if os.path.exists(base_npy + ".ok") and os.path.exists(f"{ldir}/plan.json"):
        shutil.copy(f"{ldir}/plan.json", plan_path); r = subprocess.CompletedProcess([], 0, open(base_npy + ".ok").read(), "")
        print("layers: base pass reused", file=sys.stderr)
    else:
        r = run_pass({**env, "GT_LAYER": "base", "GT_LAYER_NPY": base_npy}, "base", retry_base=True)
        if r.returncode or not os.path.exists(base_npy) or not os.path.exists(plan_path):
            sys.exit("blender layer base failed: " + "\n".join((r.stdout + r.stderr).splitlines()[-8:]))
        shutil.copy(plan_path, f"{ldir}/plan.json")
        open(base_npy + ".ok", "w").write("\n".join(l for l in r.stdout.splitlines() if l.startswith("GT:")))
    for l in r.stdout.splitlines():
        if l.startswith("GT: avatar omitted") or l.startswith("GT: avatar stand-in"): print(l[4:], file=sys.stderr)
    build = next((float(l.split()[3]) for l in r.stdout.splitlines() if l.startswith("GT: build seconds")), None)
    plan = layers.read_plan(plan_path); budget = layers.batch_budget_verts(meta["batches"], avail_mb)
    batches = layers.plan_batches(plan, budget)
    if os.environ.get("GT_LAYER_MAX_BATCHES"): batches = batches[:int(os.environ["GT_LAYER_MAX_BATCHES"])]   # test hook: GT_LAYER_MAX_BATCHES=0 = the base pass only
    print(f"layers: {sum(1 for p in plan if p['visible'])}/{len(plan)} avatars in view, {len(batches)} batch pass(es), budget {budget} vertices each", file=sys.stderr)
    order = []; skipped = []
    def do(groups):
        import hashlib
        npy = f"{ldir}/batch-{hashlib.sha1(','.join(groups).encode()).hexdigest()[:12]}.npy"   # stable name: a rerun finds it
        if os.path.exists(npy + ".ok") and os.path.exists(npy): order.append(npy); print(f"layers: batch {','.join(g[7:] for g in groups)} reused", file=sys.stderr); return
        r = run_pass({**env, "GT_LAYER": "batch", "GT_LAYER_AVATARS": ",".join(groups), "GT_LAYER_NPY": npy}, f"batch {','.join(g[7:] for g in groups)}")
        if r.returncode == -9 and len(groups) > 1:
            for half in layers.split_batch(groups): do(half)
            return
        if r.returncode or not os.path.exists(npy):
            print(f"layers: batch {groups} failed (exit {r.returncode}): its avatar(s) are left out", file=sys.stderr); skipped.extend(groups); return
        order.append(npy); open(npy + ".ok", "w").write("ok")
    for g in batches: do(g)
    # composite (scene-linear), glow bloom, ONE tonemap on the finished frame, then the same outputs as a single-pass photo hd
    base = np.load(base_npy); h, w = base.shape[:2]
    rgb = layers.composite(base, (lambda p=p: (np.load(p), *layers.read_haze(p)) for p in order)); del base
    gp = base_npy[:-4] + "-glow.npy"
    if os.path.exists(gp):
        st = hdr_post.settings_from_env(env); rgb += hdr_post.bloom(np.load(gp), st["glow_iterations"], st["glow_strength"]).astype(np.float32)
    ldr, info = hdr_post.firestorm_ldr(rgb, meta.get("env"), 2.0 ** float(env.get("GT_EXPOSURE", "0")), hdr_post.settings_from_env(env))
    Image.fromarray((np.clip(ldr[::-1], 0, 1) * 255 + 0.5).astype(np.uint8), "RGB").save(out); del ldr   # Blender rows are bottom-up
    hdr = out[:-4] + ".hdr"; hdr_post.write_rgbe(hdr, rgb[::-1])
    exr = out[:-4] + ".exr"; np.save(f"{ldir}/final.npy", rgb); del rgb
    rr = subprocess.run([BLENDER, "-b", "--factory-startup", "-noaudio", "--python", f"{HERE}/cloud-render/npy_to_exr.py", "--", f"{ldir}/final.npy", exr], capture_output=True, text=True)
    files = [out] + ([exr] if os.path.exists(exr) else []) + [hdr]
    for f_ in ([] if os.environ.get("GT_LAYER_KEEP") else glob.glob(f"{ldir}/*.npy")): os.remove(f_)
    if not os.environ.get("GT_LAYER_KEEP"):
        for f_ in glob.glob(f"{ldir}/*.ok") + [f"{ldir}/resume-key.txt"]:
            try: os.remove(f_)
            except OSError: pass   # keep the per-pass logs (layers/pass-N.log) for diagnosis
    print(f"layers: composited {len(order)} batch layer(s) over the base, tonemap {json.dumps(info)}" + (f"; left out {len(skipped)} avatar(s)" if skipped else ""), file=sys.stderr)
    return [out], [p for p in files[1:]], [round(time.time() - t0, 1)], build

def bake_keys(meta, doc):
    """Exact bake-<key>.j2c keys needed: batch bake: refs + stand-in heads for placeholder others."""
    keys = set()
    for b in meta.get("batches", []):
        t = b.get("tex") or ""
        if t.startswith("bake:"): keys.add(t[5:])
    return keys  # stand-ins are neutral grey (no head bake)

def bake_cache_key(data, cap):
    """Decoded-bake cache name: content hash of the .j2c + the thumbnail cap (a bake's bytes change when its avatar re-bakes)."""
    import hashlib
    return f"{hashlib.sha1(data).hexdigest()[:24]}.{int(cap)}.png"

def place(src, dst):
    """hard link (same inode and mtime, so the alpha index entry stays valid), else copy"""
    try:
        if os.path.lexists(dst): os.remove(dst)
        os.link(src, dst)
    except OSError:
        shutil.copyfile(src, dst)

def cached_bakes(d, only, cap, work):
    """bake-<key>.j2c in export d -> work/tex/bake-<key>.png, decoding only bakes not seen before (work/bakecache).
    Warehouse 21: ~300 bakes for 50 avatars took 12-14 s to decode on every look. -> (written, cache hits)"""
    import glob, concurrent.futures as cf
    cache = f"{work}/bakecache"; os.makedirs(cache, exist_ok=True)
    todo, hits, n = [], 0, 0
    have = {os.path.basename(f)[5:-4] for f in glob.glob(f"{d}/bake-*.j2c")}
    for old in glob.glob(f"{work}/tex/bake-*.png"):  # 2026-10-11: drop bakes from earlier exports (stale alpha hid David's legs)
        if os.path.basename(old)[5:-4].split(".")[0] not in have: os.remove(old)
    for f in glob.glob(f"{d}/bake-*.j2c"):
        k = os.path.basename(f)[5:-4]
        if only is not None and k not in only or not handler.BAKE_KEY.fullmatch(k): continue
        data = open(f, "rb").read(); c = f"{cache}/{bake_cache_key(data, cap)}"
        if os.path.exists(c): os.utime(c); place(c, f"{work}/tex/bake-{k}.png"); hits += 1; n += 1   # a hit refreshes its age (LRU prune)
        else: todo.append((k, data, c))
    if todo:  # processes: decode + thumbnail + PNG encode hold the GIL long enough that threads managed ~2x on 8 cores
        with cf.ProcessPoolExecutor(min(8, os.cpu_count() or 4)) as ex:
            for (k, _, c), ok in zip(todo, ex.map(_decode_bake_to, [(data, c, cap) for _, data, c in todo])):
                if ok: place(c, f"{work}/tex/bake-{k}.png"); n += 1
    return n, hits

def _decode_bake_to(args):
    data, c, cap = args
    im = make_job.decode_bake_bytes(data, cap)
    if im is None: return False
    tmp = f"{c}.{os.getpid()}.tmp.png"; im.convert("RGBA").save(tmp); os.replace(tmp, c)
    return True

def alpha_from_extrema(lo, hi):
    """[has cut-out, max alpha] as render_mesh's pixel scan computes them on floats v/255: any texel < 0.98, max"""
    return [lo < 250, hi / 255.0]

def alpha_stats_png(path):
    from PIL import Image
    with Image.open(path) as im:
        if im.mode not in ("RGBA", "LA", "PA") and "transparency" not in im.info: return [False, 1.0]
        return alpha_from_extrema(*im.convert("RGBA").getchannel("A").getextrema())

def index_fresh(entry, st):
    """an alpha-index entry [size, mtime_ns, cut, amax] still describes the file with stat st"""
    return bool(entry) and entry[0] == st.st_size and entry[1] == st.st_mtime_ns

def write_manifest(work, paths):
    """work/tex-manifest.json: texture/bake key -> file, file name -> alpha stats (index kept across looks in
    work/alpha-index.json, so a texture is scanned once ever). render_mesh then never reads pixels in Python."""
    import concurrent.futures as cf
    ix_path = f"{work}/alpha-index.json"
    try: index = json.load(open(ix_path))
    except (OSError, ValueError): index = {}
    files = sorted(set(paths.values())); alpha = {}; todo = []
    for f in files:
        try: st = os.stat(f)
        except OSError: continue
        e = index.get(os.path.basename(f))
        if index_fresh(e, st): alpha[os.path.basename(f)] = e[2:]
        else: todo.append((f, st))
    def one(t):
        f, st = t
        try: return os.path.basename(f), [st.st_size, st.st_mtime_ns, *alpha_stats_png(f)]
        except Exception: return os.path.basename(f), None
    with cf.ThreadPoolExecutor(min(8, os.cpu_count() or 4)) as ex:
        for name, e in ex.map(one, todo):
            if e: index[name] = e; alpha[name] = e[2:]
    if todo:
        json.dump(index, open(ix_path + ".tmp", "w")); os.replace(ix_path + ".tmp", ix_path)
    json.dump({"paths": paths, "alpha": alpha}, open(f"{work}/tex-manifest.json", "w"))
    return len(todo)

def export_stages(text):
    """Look.cs export sub-stages "prims=1.2(20696),bakes=3.4(...)" -> {"prims": 1.2, ...} (details dropped; not summed into the total)"""
    out = {}
    for part in re.findall(r"(\w+)=([0-9.]+)", text or ""):
        out[part[0]] = float(part[1])
    return out

def crowd_summary(others):
    """mesh.json others -> how many rendered complete vs as stand-ins (still loading, or no attachments in the export)"""
    stand = [o for o in others if o.get("placeholder")]
    return {"complete": len(others) - len(stand), "stand_in": len(stand), "stand_in_names": [o.get("name") or o.get("group", "?") for o in stand]}

def main(a):
    install_cancel_handlers()
    fast, far, headshot = "--fast" in a, "--far" in a, "--headshot" in a; a = [x for x in a if x not in ("--fast", "--far", "--headshot")]
    hd_arg = next(((x.split("=", 1)[1] if "=" in x else "") for x in a if x == "--hd" or x.startswith("--hd=")), None)
    a = [x for x in a if not (x == "--hd" or x.startswith("--hd="))]
    profile = next((x.split("=", 1)[1] for x in a if x.startswith("--profile=")), DEFAULT_PROFILE)
    a = [x for x in a if not x.startswith("--profile=")]
    fov = next((x.split("=", 1)[1] for x in a if x.startswith("--fov=")), None); a = [x for x in a if not x.startswith("--fov=")]
    no = [y for x in a if x.startswith("--no=") for y in x[5:].split(",") if y]; a = [x for x in a if not x.startswith("--no=")]
    sky = next((x.split("=", 1)[1] for x in a if x.startswith("--sky=")), None); a = [x for x in a if not x.startswith("--sky=")]
    if sky and hd_arg is None: sys.exit("--sky needs --hd (her own looks never use the environment)")
    vw = next((x.split("=", 1)[1] for x in a if x.startswith("--views=")), ""); a = [x for x in a if not x.startswith("--views=")]
    try: a, opts = look_scope.parse_options(a)
    except ValueError as e: sys.exit(str(e))
    hovercheck = len(a) >= 2 and a[1] == "hovercheck"
    if not vw and opts["views"]: vw = opts["views"]   # a preset's default side list
    try: bviews = body_views(vw)
    except ValueError as e: sys.exit(str(e))
    if len(a) >= 2 and a[1] == "hovercheck": a = [a[0], "view", *a[2:]]; fast = True; os.environ.update({"GT_HOVER_CHECK": "0" if os.environ.get("GT_SEAT_CHECK") == "1" else "1", "GT_VIEW_OVERRIDE": look_scope.hovercheck_view(os.environ), "GT_RES": "640x400", "GT_HC_SAMPLES": "32", "GT_EXPOSURE": os.environ.get("GT_EXPOSURE", hovercheck_exposure())})
    if len(a) < 2 or a[1] not in ("view", "self", "around", "at") or (a[1] == "at") != (len(a) > 2): sys.exit(__doc__)
    d, mode, target = a[0], a[1], " ".join(a[2:]).strip().lower()
    if headshot and hd_arg == "": hd_arg = "square"   # headshot default frame (--hd=landscape|portrait still wins)
    try: hd, hd_env = hd_settings(hd_arg, mode, profile, no)
    except ValueError as e: sys.exit(str(e))
    if headshot and not (hd and mode == "self"): sys.exit("--headshot needs self --hd (head and shoulders photo)")
    if hd and fov:   # `photo hd ... fov <deg>`
        try: f = float(fov); assert 10 <= f <= 120
        except (ValueError, AssertionError): sys.exit(f"bad fov '{fov}' (10..120 degrees, vertical)")
        hd_env["GT_HD_FOV"] = f"{f:g}"
        if headshot: hd_env["GT_HEADSHOT_FOV"] = f"{f:g}"
    if sky and sky.lower() != "shared" and sky.lower() not in llsky.presets():
        sys.exit(f"unknown sky preset '{sky}' (shared, {', '.join(sorted(llsky.presets()))})")
    if hd: fast = False; os.environ.update({k: v for k, v in hd_env.items() if k.startswith("GT_TEX_CAP")})
    full_json = f"{d}/scene.full.json"   # a filtered render keeps the export's original here: the hover check re-renders the same export after a fix
    doc = json.load(open(full_json if os.path.exists(full_json) else f"{d}/scene.json")); me = doc["me"]["pos"]; t0 = time.time(); times = {}
    # render scope (look_scope.py): only her own `look self` and the hover check; photo hd and the other looks keep the full scene
    scoped = (mode == "self" and not hd) or hovercheck
    if hovercheck and opts["preset"] is None and look_scope.is_default(opts) and os.environ.get("GT_HC_FULL") != "1":
        # the automatic hover check draws only what it measures (2026-10-26): her + the floor under her, or her + the seat; GT_HC_FULL=1 = the old full scene
        pre = look_scope.hovercheck_preset(doc); opts = {**opts, **look_scope.PRESETS[pre], "preset": pre}
    if not scoped and not look_scope.is_default(opts): sys.exit("render options (--preset --scope --floor --small ...) apply to `look self` and the hover check only")
    scope, floor, small = opts["scope"], opts["floor"], opts["small"]
    if scoped and look_scope.needs_filter(opts):
        doc, sinfo = look_scope.filter_scene(doc, opts)
        if not os.path.exists(full_json): shutil.copyfile(f"{d}/scene.json", full_json)
        json.dump(doc, open(f"{d}/scene.json", "w")); print("scope: " + json.dumps(sinfo), file=sys.stderr)
    if scoped:
        env_opts, quick = look_scope.env_for(opts); os.environ.update(env_opts); fast = fast or quick
    # photo hd: always the real surroundings (David 2026-10-13: no studio backdrop, `self` too): scene path with
    # terrain, water, sky from the export's environment; the 96 m backdrop when the export reaches that far
    photo_self = bool(hd) and mode == "self"
    if hd: far = far or float(doc.get("radius") or 0) >= 96; terrain_hd = True
    else: terrain_hd = False
    # her own quick `look self` (2026-10-26, David: "fix your renderer so it shows a floor"): the full body is drawn in the real scene
    # (the floor under her + a reference line at floor height + a low level side camera) so her feet / floor contact can be judged by
    # eye; the scene mesher with the near export (8 m), the face close-up still reads only her avatar group from the same mesh
    self_floor = mode == "self" and not hd
    if self_floor: os.environ["GT_SELF_FLOOR"] = "1"
    mmode = "view" if photo_self or self_floor else mode
    # her surroundings: whole objects reaching within 30 m (Highest LOD within 12); with --far also objects out to 96 m,
    # those centred beyond 30 m as backdrop at a screen-size LOD; `self` meshes her alone. --roots=32: the 32 m export's
    # linksets even from a 96 m export (an older client that still exports 96 m)
    args = mesher_args(d, mmode, me, far, float(doc.get("radius") or 96))
    if scoped and scope == "nearby": args = look_scope.nearby_mesher_args(d, me)
    args += lod_args(hd_env if hd else {})
    if mode == "at":  # she turns her head toward the target (scene-mesher --look); an avatar's head ~0.7 m above its agent position
        av = next((v for v in doc.get("avatars", []) if target in str(v.get("name", "")).lower() and "pos" in v), None)
        obj = next((p for p in doc["prims"] if target in str(p.get("name", "")).lower() and "world_pos" in p), None)
        pt = [av["pos"][0], av["pos"][1], (av["pos"][2] or 0) + 0.7] if av else obj["world_pos"] if obj else None
        if pt: args.append("--look=" + ",".join(str(v or 0) for v in pt))
    r, mesh_retried = run_mesher(lambda a_, e_: run_child(["nice", "-n", "10", DOTNET, MESHER] + a_, env=e_), args, mesher_env(os.environ))
    if r.returncode: sys.exit("scene-mesher failed: " + mesher_error(r.stderr or r.stdout))
    mesh_warn = [l for l in (r.stderr or "").splitlines() if l.startswith("warning:")]
    if mesh_retried: mesh_warn.append("warning: scene-mesher ran out of memory once; retried with the far avatars simplified")
    times["mesh"] = round(time.time() - t0, 1)
    meta = json.load(open(f"{d}/mesh.json")); meta["backdrop"] = far or bool(hd)   # photo hd: the sky gradient too
    # environment (David 2026-10-13): photo hd follows the shared (parcel/region) EEP environment, or the named preset
    # (--sky=sunset); her own quick looks ignore it entirely: fixed neutral sun + sky, whatever the time of day
    meta["env"] = env_for(doc, hd, sky); gold = golden_hour_env(doc, meta["env"], photo_self, sky)
    if gold and not mesh_under_roof(meta, f"{d}/mesh.bin"):
        meta["env"] = gold; print("photo hd portrait: sun below the horizon outdoors -> golden hour (sunset sky, sun azimuth kept)", file=sys.stderr)
    if hd: print(llsky.env_log_line(meta.get("env")), file=sys.stderr)
    if far or terrain_hd: meta["water_height"] = doc.get("water_height")
    os.makedirs(f"{WORK}/tex", exist_ok=True); shutil.move(f"{d}/mesh.bin", f"{WORK}/mesh.bin")
    tj = (far or terrain_hd or self_floor) and doc.get("terrain") or {"x0": 0, "y0": 0, "step": 1, "nx": 0, "ny": 0, "heights": []}  # region heightmap (exports 2026-10-04+)
    if terrain_hd: tj = {**tj, "composition": terrain_composition(doc, f"{WORK}/tex")}
    json.dump(tj, open(f"{WORK}/terrain.json", "w"))
    # bakes: only agents in this mesh (not every bake-*.j2c in a crowded export — was ~55–100 s)
    t = time.time()
    bake_cap = 2048 if hd else 256 if mode == "around" or (scoped and small) else (512 if fast else 1024)
    only = bake_keys(meta, doc)
    n_bake, bake_hits = cached_bakes(d, only, bake_cap, WORK)
    times["bakes"] = round(time.time() - t, 1)
    if hd: meta["particles"] = particle_sources(doc, me, float(doc.get("radius") or 32))
    json.dump(meta, open(f"{WORK}/mesh.json", "w"))
    # around: diffuse only, smaller caps (nav: who's there / obstacles — not fabric normal maps)
    if mode == "around":
        os.environ.setdefault("GT_TEX_MAPS", "0")
        os.environ.setdefault("GT_TEX_CAP_AVATAR", "512")
        os.environ.setdefault("GT_TEX_CAP_SCENE", "256")
    # photo hd of a crowd that one Blender process could not hold: layered passes (layers.py); a pass carries ~1/4 of the crowd's textures
    layered = bool(hd) and layers.needs_layers(meta["batches"], read_mem_available(), int(os.environ.get("GT_MEM_FLOOR_MB", "1500")), layers.layers_mode())
    if layered: os.environ.setdefault("GT_LAYER_TEX_FRAC", "0.25"); print("photo hd: crowd too big for one pass: layered render", file=sys.stderr)
    if hd:   # the viewer's texture streaming: discard levels from on-screen size, bias under memory pressure
        os.environ.setdefault("GT_TEX_DIST", "1"); os.environ["GT_RES"] = hd_env.get("GT_RES", "3840x2160")
        _avail = read_mem_available()
        os.environ.setdefault("GT_TEX_BUDGET_MB", str(tex_budget_mb(_avail, geom_mb=hd_geom_mb(meta["batches"], layered))))
        if layered: os.environ.setdefault("GT_BVH_COMPACT", "1")   # every layered pass carries the multi-million-triangle world
        os.environ.setdefault("GT_HD_BANDS", str(hd_bands(_avail)))
    info = {}; err = handler.fetch_textures(meta, info, WORK)
    if err: sys.exit(err)
    if hd: print(f"textures: {json.dumps({k: info['textures'].get(k) for k in ('requested', 'est_mb', 'est_mb_before_budget', 'discard_bias', 'budget_mb', 'sizes')})}", file=sys.stderr)
    times["textures"] = info["textures"]["seconds"]
    t = time.time()
    bake_paths = {"bake:" + k: f"{WORK}/tex/bake-{k}.png" for k in only if os.path.exists(f"{WORK}/tex/bake-{k}.png")}
    proj_paths = {}
    for u in projector_textures(meta):   # projector light textures (photo hd): not on any face, so fetched here
        try: proj_paths[u] = handler.fetch_tex(u, f"{WORK}/tex", 512)[1]
        except Exception as e: print(f"projector texture {u}: {e}", file=sys.stderr)
    n_scanned = write_manifest(WORK, {**info.get("tex_paths", {}), **bake_paths, **{k: v for k, v in proj_paths.items() if v}})
    times["manifest"] = round(time.time() - t, 1)
    view = ("headshot" if headshot else "portrait") if photo_self else VIEWS.get(mode)
    if os.environ.get("GT_VIEW_OVERRIDE"): view = os.environ["GT_VIEW_OVERRIDE"]   # hovercheck: the low side view
    if mode == "at":  # an avatar's name (mesh.json "others") or an object's name (scene.json root prims), first substring match
        who = next((o["name"] for o in meta.get("others", []) if target in o["name"].lower()), None)
        obj = next((p for p in doc["prims"] if target in str(p.get("name", "")).lower() and "world_pos" in p), None)
        if who: view = "at:" + who
        elif obj: view = "at:" + ",".join(str(v or 0) for v in obj["world_pos"])
        else:
            near = [o["name"] for o in meta.get("others", [])] + sorted({p["name"] for p in doc["prims"] if p.get("name")})[:20]
            sys.exit(f"nothing called '{target}' in view; avatars/objects: {', '.join(near) or 'none'}")
    out_dir = PHOTO_OUT if hd else OUT
    os.makedirs(out_dir, exist_ok=True); stamp = time.strftime("%Y%m%d-%H%M%S"); outs = []
    for kind in ((["body"] if bviews else ["face", "body"]) if mode == "self" and not hd else ["scene"]):
        out = f"{out_dir}/{'photo' if hd else 'look'}-{stamp}-{mode}{'-' + kind if mode == 'self' and not hd else ''}.{'png' if hd else 'jpg'}"; t = time.time()
        env = {**os.environ, "GT_SAMPLES": os.environ.get("GT_HC_SAMPLES") or "8" if fast else "12" if mode == "around" else "48", **({"GT_VIEW": view} if view else {}),
               **({"GT_BODY_VIEWS": bviews} if kind == "body" and bviews else {}), **hd_env}
        if mode == "around":
            env.setdefault("GT_RES", "640x360")
            env.setdefault("GT_NOSKY", "1")
            env.setdefault("GT_DENOISE", "0")
            env.setdefault("GT_MIN_TRIS", "12")  # drop dust; keep chairs/walls/avatars
        if layered and kind == "scene":
            def refetch():
                info2 = {}
                if not handler.fetch_textures(meta, info2, WORK):
                    write_manifest(WORK, {**info2.get("tex_paths", {}), **bake_paths, **{k: v for k, v in proj_paths.items() if v}})
                    print(f"layer base retry: bias {os.environ['GT_TEX_BIAS']}, textures ~{info2['textures']['est_mb']} MB", file=sys.stderr)
            got, hdr_files, rend, build = render_layered(out, env, meta, refetch, read_mem_available())
        else:
            for attempt in range(3):  # Blender has segfaulted in Mesh.update() (4.2 once; 4.5 often before render_mesh dropped degenerate triangles); a rerun is usually clean
                if attempt:
                    if r.returncode != -9 and attempt > 1: break
                    env = {**env, **retry_env(r.returncode, hd, attempt)}
                    if hd and r.returncode == -9:   # memory-guard / OOM kill: re-stream textures at a higher discard bias
                        os.environ["GT_TEX_BIAS"] = env["GT_TEX_BIAS"]; os.environ["GT_TEX_BUDGET_MB"] = env["GT_TEX_BUDGET_MB"]
                        info2 = {}
                        if not handler.fetch_textures(meta, info2, WORK):
                            info = info2; write_manifest(WORK, {**info2.get("tex_paths", {}), **bake_paths, **{k: v for k, v in proj_paths.items() if v}})
                            print(f"retry {attempt}: bias {env['GT_TEX_BIAS']}, textures ~{info2['textures']['est_mb']} MB", file=sys.stderr)
                r = run_mem_guarded(["nice", "-n", "10", BLENDER, "-b", "--factory-startup", "-noaudio", "-t", "0", "--python",
                                     f"{HERE}/cloud-render/render_mesh.py", "--", WORK, kind, "CYCLES", out], env)
                if r.returncode >= 0: break
            lines = r.stdout.splitlines()
            got = [l.split()[-1] for l in lines if l.startswith("GT: render seconds")]
            for l in lines:
                if l.startswith("GT: avatar omitted") or l.startswith("GT: avatar stand-in"): print(l[4:], file=sys.stderr)
            hdr_files = [x for l in lines if l.startswith("GT: hdr master") for x in l.split()[3:5]]   # photo hd: EXR + .hdr masters
            rend = [float(l.split()[3]) for l in lines if l.startswith("GT: render seconds")]
            for l in lines:
                fl = client_line(l)
                if fl is not None: print(fl)   # hovercheck: the measured gap (and the seat's support reading), on stdout for the client
            build = next((float(l.split()[3]) for l in lines if l.startswith("GT: build seconds")), None)
            if r.returncode or not got: sys.exit(f"blender {kind} failed: " + "\n".join((r.stdout + r.stderr).splitlines()[-8:]))
        if hd:   # the PNG is the photo (David 2026-10-13: small but lossless); a quality-95 JPG next to it, secondary
            from PIL import Image
            for p in list(got):
                Image.open(p).convert("RGB").save(p[:-4] + ".jpg", quality=95, subsampling=0, optimize=True); got.append(p[:-4] + ".jpg")
                info_png = optimize_png(p); print(f"png {p}: {info_png}", file=sys.stderr)
        got += hdr_files
        outs += got; times[kind] = round(time.time() - t, 1)
        if build is not None: times["build"] = build
        times["render_views"] = rend
    try:   # keep the other UUID-keyed disk caches under their caps (handler.prune_aux_caches); never fails a render
        mc = os.environ.get("SCENE_MESHER_CACHE") or os.path.join(os.path.expanduser("~"), ".cache", "scene-mesher")
        aux = handler.prune_aux_caches(WORK, os.environ.get("GT_BAKE_CACHE", "/workspace/secondlife/vision/bake-cache"), mc)
        for k_, v_ in aux.items():
            if v_[3]: print(f"cache {k_}: evicted {v_[3]} files ({v_[1] >> 20} -> {v_[2] >> 20} MB)", file=sys.stderr)
    except Exception as e: print(f"cache prune skipped: {e}", file=sys.stderr)
    for p in outs: print(p)
    crowd = crowd_summary(meta.get("others", []))
    if crowd["complete"] + crowd["stand_in"]:
        print(f"avatars: {crowd['complete']} complete, {crowd['stand_in']} still loading (grey stand-ins)"
              + (": " + ", ".join(crowd["stand_in_names"][:8]) + (" ..." if crowd["stand_in"] > 8 else "") if crowd["stand_in"] else ""))
    pre = dict(kv.split("=") for kv in os.environ.get("GT_LOOK_PRE_S", "").split(",") if "=" in kv)  # Look.cs: wait, export
    for k_, v_ in pre.items(): times["client_" + k_] = float(v_)
    if os.environ.get("GT_LOOK_EXPORT_S"): times["client_export_stages"] = export_stages(os.environ["GT_LOOK_EXPORT_S"])
    print(json.dumps({"mode": mode, "target": view if mode == "at" else None, "fast": fast, "far": far, "hd": hd, "seconds": times, "total": round(time.time() - t0, 1), "total_with_client": round(time.time() - t0 + sum(float(v_) for v_ in pre.values()), 1),
                      "others": [o["name"] for o in meta.get("others", [])], "avatars": crowd, "textures": info["textures"], "bakes": n_bake, "bake_cache_hits": bake_hits}
                     | ({"mesh_warnings": mesh_warn} if mesh_warn else {}) | ({"layers": LAYER_STATS} if LAYER_STATS else {})))

if __name__ == "__main__":
    main(sys.argv[1:])
