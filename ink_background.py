"""Local X11 luminance sampling. No pixels leave the worker."""
import ctypes as C
from functools import lru_cache
import sys


def theme_for(value, current):
    if value < 105:
        return "dark"
    if value > 143:
        return "light"
    return current


@lru_cache(maxsize=1)
def _api():
    x = C.CDLL("libxcb.so.1")
    ptr, uint = C.c_void_p, C.c_uint32
    x.xcb_connect.argtypes = [C.c_char_p, ptr]
    x.xcb_connect.restype = ptr
    x.xcb_disconnect.argtypes = [ptr]
    x.xcb_disconnect.restype = None
    x.xcb_get_image.argtypes = [ptr, C.c_uint8, uint, C.c_int16, C.c_int16,
                                C.c_uint16, C.c_uint16, uint]
    x.xcb_get_image.restype = uint
    x.xcb_get_image_reply.argtypes = [ptr, uint, ptr]
    x.xcb_get_image_reply.restype = ptr
    x.xcb_get_image_data_length.argtypes = [ptr]
    x.xcb_get_image_data.argtypes = [ptr]
    x.xcb_get_image_data.restype = ptr
    free = C.CDLL(None).free
    free.argtypes = [ptr]
    free.restype = None
    return x, free


def brightness(root, left, top, width, height):
    """Read five narrow strips around the ridge on a private XCB connection."""
    if sys.byteorder != "little" or left < 0 or top < 0:
        return None
    x, free = _api()
    conn = x.xcb_connect(None, None)
    if not conn:
        return None
    try:
        cookies = [x.xcb_get_image(conn, 2, root, left + width // 8,
                                   top + height * row // 10, width * 3 // 4, 1, 0xffffffff)
                   for row in (3, 4, 5, 6, 7)]
        levels = []
        for cookie in cookies:
            reply = x.xcb_get_image_reply(conn, cookie, None)
            if not reply:
                continue
            try:
                size = x.xcb_get_image_data_length(reply)
                if size != 4 * (width * 3 // 4):
                    continue
                row = C.string_at(x.xcb_get_image_data(reply), size)
                for i in range(0, size, 16):
                    b, g, r = row[i:i+3]
                    levels.append((54*r + 183*g + 19*b) >> 8)
            finally:
                free(reply)
        if levels:
            # Trim extreme pixels so text and the overlay itself have less influence.
            levels.sort()
            cut = len(levels) // 6
            middle = levels[cut:len(levels)-cut]
            return sum(middle) / len(middle)
    finally:
        x.xcb_disconnect(conn)


# ---------------------------------------------------------------- grid sample
_GRID_COLS = 60               # sample_grid() output: 60*30 row-major bytes.
_GRID_ROWS = 30
_X_STEPS = (1, 2, 3)          # three probes across a cell: k/4 of its width.
_Y_STEPS = (1, 2)             # two probes down a cell: m/3 of its height.


def sample_grid(root, left, top, width, height):
    """Fetch only the floating window once and grade it 60x30 (or None).

    One xcb_get_image covers just the overlay rectangle, so no other desktop
    pixels are read. The rectangle splits into 60x30 cells and each cell
    keeps the median luma of six sparse probes (three across, two down), so
    the window's own ink strokes - a minority of the probes in every cell -
    cannot drag the value. The probe count is fixed, which keeps HiDPI (a
    larger physical rectangle) just as cheap. Returns row-major bytes of
    length 60*30 with one 0..255 brightness byte per cell, or None when
    anything fails. Raw pixels exist only inside this call: nothing is
    cached, stored or written anywhere.
    """
    if (sys.byteorder != "little" or left < 0 or top < 0
            or width <= 0 or height <= 0
            or left > 0x7fff or top > 0x7fff
            or width > 0xffff or height > 0xffff):
        return None
    x, free = _api()
    conn = x.xcb_connect(None, None)
    if not conn:
        return None
    try:
        cookie = x.xcb_get_image(conn, 2, root, left, top, width, height,
                                 0xffffffff)
        reply = x.xcb_get_image_reply(conn, cookie, None)
        if not reply:
            return None
        try:
            size = x.xcb_get_image_data_length(reply)
            data = C.string_at(x.xcb_get_image_data(reply), size)
        finally:
            free(reply)
        stride, bpp = 4 * width, 4          # depth 24 or 32 at 32bpp.
        if size != stride * height:
            stride = 4 * ((3 * width + 3) // 4)      # 24bpp padded scanlines.
            if size == stride * height:
                bpp = 3
            elif size == 3 * width * height:         # 24bpp tightly packed.
                stride, bpp = 3 * width, 3
            else:
                return None
        span_x, span_y = 4 * _GRID_COLS, 3 * _GRID_ROWS
        probe_x = [tuple(((4 * col + k) * width // span_x) * bpp for k in _X_STEPS)
                   for col in range(_GRID_COLS)]
        grid = bytearray(_GRID_COLS * _GRID_ROWS)
        for row in range(_GRID_ROWS):
            bases = tuple(((3 * row + m) * height // span_y) * stride
                          for m in _Y_STEPS)
            for col in range(_GRID_COLS):
                probes = []
                for base in bases:
                    for off in probe_x[col]:
                        b, g, r = data[base + off:base + off + 3]
                        probes.append((54 * r + 183 * g + 19 * b) >> 8)
                probes.sort()
                grid[row * _GRID_COLS + col] = (probes[2] + probes[3]) >> 1
        return bytes(grid)
    finally:
        x.xcb_disconnect(conn)
