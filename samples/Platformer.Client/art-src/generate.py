"""Generates the Platformer sample's pixel art, sound effects and music (Python stdlib only).

    python samples/Platformer.Client/art-src/generate.py

Writes ../assets/tiles.png (8 tiles of 16x16 in one row, matching tiles.tsj) and ../assets/player.png
(7 frames of 16x16: idle 0-1, run 2-5, jump 6). Deterministic, so re-running gives identical files.

Audio, all mono 22050 Hz WAV: sound effects (jump, coin, land, menu_move, menu_select, level_complete, 16-bit), a
crackling torch loop (16-bit) for the spatial source, and two looping chiptune tracks (music_menu, music_level, 8-bit
to stay under 500 KB each). Each track is a whole number of bars, so it loops seamlessly.
"""
import math
import os
import random
import struct
import zlib

T = 16
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "assets")

# --- PNG writer -------------------------------------------------------------------------------------------------


def write_png(path, width, height, pixels):
    """pixels: list of rows, each a list of (r, g, b, a)."""
    raw = b"".join(b"\x00" + bytes(c for px in row for c in px) for row in pixels)

    def chunk(kind, data):
        body = kind + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n"
    png += chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))  # 8-bit RGBA
    png += chunk(b"IDAT", zlib.compress(raw, 9))
    png += chunk(b"IEND", b"")
    with open(path, "wb") as f:
        f.write(png)


def hexc(s, a=255):
    return (int(s[0:2], 16), int(s[2:4], 16), int(s[4:6], 16), a)


CLEAR = (0, 0, 0, 0)


def blank():
    return [[CLEAR] * T for _ in range(T)]


def from_grid(grid, palette):
    return [[palette.get(ch, CLEAR) for ch in row] for row in grid]


# --- Tiles ------------------------------------------------------------------------------------------------------

rng = random.Random(7)
GRASS, GRASS_DARK = hexc("5ac54f"), hexc("33984b")
DIRT, DIRT_DARK, DIRT_LIGHT = hexc("a26b3f"), hexc("7a4a2b"), hexc("c28a55")
BRICK, BRICK_DARK, MORTAR = hexc("8d8d9e"), hexc("63637a"), hexc("4a4a5c")
PLANK, PLANK_DARK, PLANK_LIGHT = hexc("c98f4a"), hexc("8a5a2b"), hexc("e0b071")


def dirt_tile(grass_top):
    t = [[DIRT] * T for _ in range(T)]
    for _ in range(14):  # speckles
        x, y = rng.randrange(T), rng.randrange(T)
        t[y][x] = DIRT_DARK if rng.random() < 0.6 else DIRT_LIGHT
    if grass_top:
        for x in range(T):
            depth = 4 + (1 if (x * 7) % 5 == 0 else 0)  # wavy edge
            for y in range(depth):
                t[y][x] = GRASS
            t[depth][x] = GRASS_DARK
    return t


def brick_tile():
    t = [[BRICK] * T for _ in range(T)]
    for y in range(T):
        for x in range(T):
            row = y // 4
            if y % 4 == 3 or (x + (4 if row % 2 else 0)) % 8 == 7:
                t[y][x] = MORTAR
            elif y % 4 == 2:
                t[y][x] = BRICK_DARK
    return t


def plank_tile():  # a one-way-looking wooden ledge: top half planks, bottom half empty
    t = blank()
    for y in range(7):
        for x in range(T):
            t[y][x] = PLANK_LIGHT if y == 0 else PLANK_DARK if y in (3, 6) or x % 8 == 0 else PLANK
    for y in range(7, 11):  # little supports
        t[y][3] = t[y][12] = PLANK_DARK
    return t


BUSH = from_grid([
    "................",
    "................",
    "................",
    "................",
    "................",
    "................",
    "......gggg......",
    "....ggGGggg.....",
    "...gGGggGGgg....",
    "..ggGgggggGgg...",
    "..gGggGgggggg...",
    ".ggggggggGgggg..",
    ".gGgggGggggGgg..",
    ".gggggggggggggg.",
    "..gggggggggggg..",
    "................",
], {"g": GRASS_DARK, "G": GRASS})

FLOWER = from_grid([
    "................",
    "................",
    "................",
    "................",
    "................",
    "................",
    "................",
    "....r...........",
    "...rYr......y...",
    "....r......yOy..",
    "....s.......y...",
    "....s..s....s...",
    "..s.s.s.....s.s.",
    "...ss.s....s.ss.",
    "....ss......ss..",
    "................",
], {"r": hexc("e84a5f"), "Y": hexc("ffd23f"), "y": hexc("ffffff"), "O": hexc("ffb000"), "s": GRASS_DARK})

TUFT = from_grid([
    "................",
    "................",
    "................",
    "................",
    "................",
    "................",
    "................",
    "................",
    "................",
    "..G.......G.....",
    "..G..G....G..G..",
    ".gG..G.G..gG.G..",
    ".gG.gG.G.gG.gG..",
    "gGgGgGgGgGgGgGg.",
    "gggggggggggggggg",
    "................",
], {"g": GRASS_DARK, "G": GRASS})

CLOUD = from_grid([
    "................",
    "................",
    "................",
    "................",
    "......wwww......",
    "....wwwwwwww....",
    "...wwwwwwwwwww..",
    ".wwwwwwwwwwwwww.",
    "wwwwwwwwwwwwwwww",
    "wwwwwwwwwwwwwwww",
    ".sssssssssssss..",
    "................",
    "................",
    "................",
    "................",
    "................",
], {"w": hexc("ffffff", 230), "s": hexc("dbe9f4", 230)})

# Order = local tile id in tiles.tsj: 0 grass, 1 dirt, 2 brick, 3 plank, 4 bush, 5 flower, 6 tuft, 7 cloud.
tiles = [dirt_tile(True), dirt_tile(False), brick_tile(), plank_tile(), BUSH, FLOWER, TUFT, CLOUD]

# --- Player -----------------------------------------------------------------------------------------------------

PLAYER_PALETTE = {
    "H": hexc("5b3a1e"),  # hair
    "S": hexc("f2c29b"),  # skin
    "E": hexc("1b1b2a"),  # eye
    "R": hexc("d6413d"),  # shirt
    "B": hexc("3e5ab8"),  # trousers
    "K": hexc("2b2b2b"),  # boots
}

TOP = [  # rows 0-11, facing right
    "................",
    "................",
    ".....HHHHH......",
    "....HHHHHHH.....",
    "....HSSSSSS.....",
    "....HSSSESS.....",
    "....SSSSSSS.....",
    ".....SSSSS......",
    "....RRRRRRR.....",
    "...SRRRRRRRS....",
    "...SRRRRRRRS....",
    "....RRRRRRR.....",
]
LEGS_STAND = ["....BBBBBBB.....", "....BBB.BBB.....", "....BBB.BBB.....", "....KKK.KKK....."]
LEGS_APART = ["....BBBBBBB.....", "...BBB...BBB....", "..BBB.....BBB...", "..KKK.....KKK..."]
LEGS_PASS = ["....BBBBBBB.....", ".....BBBBB......", ".....BBBB.......", ".....KKKK......."]
LEGS_STRIDE = ["....BBBBBBB.....", "....BBB..BBB....", "...BBB....KKK...", "...KKK.........."]
LEGS_TUCK = ["....BBBBBBB.....", "...BBB...BBB....", "...KKK...KKK....", "................"]
TOP_BOB = ["................"] + TOP[:-1]  # breathing: everything above the legs one pixel lower
TOP_ARMS_UP = TOP[:7] + ["..S.SSSSS.S.....", "..SRRRRRRRS.....", "...RRRRRRR......", "....RRRRRRR.....", "....RRRRRRR....."]

frames = [
    TOP + LEGS_STAND, TOP_BOB + LEGS_STAND,                                         # idle
    TOP + LEGS_APART, TOP_BOB + LEGS_PASS, TOP + LEGS_STRIDE, TOP_BOB + LEGS_PASS,  # run
    TOP_ARMS_UP + LEGS_TUCK,                                                        # jump
]


# --- Audio ------------------------------------------------------------------------------------------------------

RATE = 22050


def write_wav(path, samples, bits=16):
    """samples: floats in -1..1. 16-bit signed or 8-bit unsigned PCM, mono."""
    if bits == 16:
        data = struct.pack("<%dh" % len(samples), *(int(max(-1.0, min(1.0, v)) * 32767) for v in samples))
    else:
        data = bytes(int(max(-1.0, min(1.0, v)) * 127) + 128 for v in samples)
    block = bits // 8
    header = b"RIFF" + struct.pack("<I", 36 + len(data)) + b"WAVE"
    header += b"fmt " + struct.pack("<IHHIIHH", 16, 1, 1, RATE, RATE * block, block, bits)
    header += b"data" + struct.pack("<I", len(data))
    with open(path, "wb") as f:
        f.write(header + data)


def square(phase, duty=0.5):
    return 1.0 if phase % 1.0 < duty else -1.0


def triangle(phase):
    x = phase % 1.0
    return 4 * x - 1 if x < 0.5 else 3 - 4 * x


def tone(freq_at, seconds, wave=square, volume=0.5, attack=0.004, release=0.03):
    """freq_at(t) gives the frequency at time t, so sweeps are easy. Linear attack/release avoid clicks."""
    n = int(seconds * RATE)
    out, phase = [], 0.0
    for i in range(n):
        t = i / RATE
        phase += freq_at(t) / RATE
        env = min(1.0, t / attack, (seconds - t) / release)
        out.append(wave(phase) * volume * max(0.0, env))
    return out


def concat(*parts):
    return [v for part in parts for v in part]


def noise(seconds, volume, decay, rng, smooth=0.0):
    out, prev = [], 0.0
    for i in range(int(seconds * RATE)):
        prev = prev * smooth + rng.uniform(-1, 1) * (1 - smooth)
        out.append(prev * volume * math.exp(-i / RATE / decay))
    return out


def mix(a, b):
    n = max(len(a), len(b))
    return [(a[i] if i < len(a) else 0) + (b[i] if i < len(b) else 0) for i in range(n)]


def midi(note):
    return 440.0 * 2 ** ((note - 69) / 12)


def sound_effects():
    arng = random.Random(11)
    fixed = lambda f: (lambda t: f)  # noqa: E731 (a constant frequency)
    sfx = {
        "jump": tone(lambda t: 280 + 2600 * t, 0.16, lambda p: square(p, 0.25), 0.35),
        "coin": concat(tone(fixed(988), 0.06, volume=0.3), tone(fixed(1319), 0.22, volume=0.3, release=0.2)),
        "land": mix(noise(0.09, 0.5, 0.025, arng, smooth=0.85), tone(lambda t: 120 - 500 * t, 0.08, triangle, 0.6)),
        "menu_move": tone(fixed(660), 0.045, lambda p: square(p, 0.25), 0.25),
        "menu_select": concat(tone(fixed(523), 0.06, volume=0.3), tone(fixed(784), 0.12, volume=0.3, release=0.08)),
        "level_complete": concat(*(tone(fixed(midi(n)), 0.1, volume=0.3) for n in (72, 76, 79)),
                                 tone(fixed(midi(84)), 0.5, volume=0.3, release=0.4)),
    }
    # A torch: soft rumble plus random crackles, 2 s, for the looping spatial source.
    torch = noise(2.0, 0.25, 1e9, arng, smooth=0.97)
    for _ in range(40):
        start = arng.randrange(0, len(torch) - 600)
        for i, v in enumerate(noise(0.025, arng.uniform(0.3, 0.7), 0.006, arng)):
            torch[start + i] += v
    sfx["torch"] = torch
    return sfx


def render_song(bpm, chords, melody, lead_duty, swing_hat=True):
    """chords: one (root midi note, 'maj'|'min') per bar. melody: per-bar lists of 8 eighth-note steps, each an index into
    the bar's chord tones (0..4, octave up from 3) or None for a rest."""
    step = 60.0 / bpm / 2  # an eighth note
    n = int(round(len(chords) * 8 * step * RATE))
    out = [0.0] * n
    drng = random.Random(3)

    def add(start, samples):
        for i, v in enumerate(samples):
            j = start + i
            if j < n:
                out[j] += v

    for bar, (root, kind) in enumerate(chords):
        third = 3 if kind == "min" else 4
        tones = [root, root + third, root + 7, root + 12, root + 12 + third]
        for k in range(8):
            t0 = int(round((bar * 8 + k) * step * RATE))
            # Bass: root on every eighth, octave jump on the off-beats.
            add(t0, tone(lambda t, f=midi(root - 24 + (12 if k % 2 else 0)): f, step * 0.9, triangle, 0.32, release=0.02))
            # Lead.
            idx = melody[bar % len(melody)][k]
            if idx is not None:
                add(t0, tone(lambda t, f=midi(tones[idx] + 12): f, step * 0.85, lambda p: square(p, lead_duty), 0.13, release=0.04))
            # Drums: kick on beats 1 and 3, hat on the off-beats.
            if k in (0, 4):
                add(t0, tone(lambda t: 140 - 900 * t, 0.1, triangle, 0.45))
            if k % 2 == 1 or not swing_hat:
                add(t0, noise(0.04, 0.12, 0.012, drng))
    return out


MENU_SONG = dict(
    bpm=100,
    chords=[(57, "min"), (53, "maj"), (48, "maj"), (55, "maj"), (57, "min"), (53, "maj"), (55, "maj"), (52, "maj")],
    melody=[[0, None, 2, 1, 2, None, 3, None], [2, None, 1, 0, 1, None, None, None],
            [4, 3, 2, None, 3, 2, 1, None], [1, None, 2, None, 0, None, None, None]],
    lead_duty=0.5,
)
LEVEL_SONG = dict(
    bpm=140,
    chords=[(48, "maj"), (57, "min"), (53, "maj"), (55, "maj"), (48, "maj"), (57, "min"), (53, "maj"), (55, "maj"),
            (53, "maj"), (55, "maj")],
    melody=[[0, 2, 3, 2, 4, 3, 2, 1], [0, None, 2, 0, 3, None, 2, None],
            [1, 2, 3, 4, 3, 2, 1, 0], [2, None, 1, None, 0, 1, 2, None]],
    lead_duty=0.25,
)


def sheet(images):
    return [sum((img[y] for img in images), []) for y in range(T)]


if __name__ == "__main__":
    os.makedirs(OUT, exist_ok=True)
    write_png(os.path.join(OUT, "tiles.png"), T * len(tiles), T, sheet(tiles))
    write_png(os.path.join(OUT, "player.png"), T * len(frames), T, sheet([from_grid(f, PLAYER_PALETTE) for f in frames]))
    for name, samples in sound_effects().items():
        write_wav(os.path.join(OUT, name + ".wav"), samples)
    write_wav(os.path.join(OUT, "music_menu.wav"), render_song(**MENU_SONG), bits=8)
    write_wav(os.path.join(OUT, "music_level.wav"), render_song(**LEVEL_SONG), bits=8)
    print("wrote tiles.png, player.png, sound effects and music to", os.path.normpath(OUT))
