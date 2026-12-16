"""Generates the Platformer sample's pixel art (Python stdlib only).

    python samples/Platformer.Client/art-src/generate.py

Writes ../assets/tiles.png (8 tiles of 16x16 in one row, matching tiles.tsj) and ../assets/player.png
(7 frames of 16x16: idle 0-1, run 2-5, jump 6). Deterministic, so re-running gives identical files.
"""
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


def sheet(images):
    return [sum((img[y] for img in images), []) for y in range(T)]


if __name__ == "__main__":
    os.makedirs(OUT, exist_ok=True)
    write_png(os.path.join(OUT, "tiles.png"), T * len(tiles), T, sheet(tiles))
    write_png(os.path.join(OUT, "player.png"), T * len(frames), T, sheet([from_grid(f, PLAYER_PALETTE) for f in frames]))
    print("wrote tiles.png and player.png to", os.path.normpath(OUT))
