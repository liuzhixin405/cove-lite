"""Read scalar metadata from a GGUF file header (stdlib only, arrays skipped)."""
import struct

_SCALAR = {0: "<B", 1: "<b", 2: "<H", 3: "<h", 4: "<I", 5: "<i", 6: "<f", 7: "<?", 10: "<Q", 11: "<q", 12: "<d"}


def _str(f):
    (n,) = struct.unpack("<Q", f.read(8))
    return f.read(n).decode("utf-8", "replace")


def _skip_or_read(f, t):
    if t in _SCALAR:
        fmt = _SCALAR[t]
        return struct.unpack(fmt, f.read(struct.calcsize(fmt)))[0]
    if t == 8:
        return _str(f)
    if t == 9:
        (et,) = struct.unpack("<I", f.read(4))
        (n,) = struct.unpack("<Q", f.read(8))
        vals = [_skip_or_read(f, et) for _ in range(n)]
        if et in _SCALAR and n <= 64:
            return vals
        return f"<array type={et} len={n}>"
    raise ValueError(f"unknown gguf type {t}")


def read_metadata(path, keep=lambda k: not k.startswith("tokenizer.")):
    out = {}
    with open(path, "rb") as f:
        if f.read(4) != b"GGUF":
            raise ValueError("not a GGUF file")
        (ver,) = struct.unpack("<I", f.read(4))
        n_tensors, n_kv = struct.unpack("<QQ", f.read(16))
        out["_version"] = ver
        out["_n_tensors"] = n_tensors
        for _ in range(n_kv):
            k = _str(f)
            (t,) = struct.unpack("<I", f.read(4))
            v = _skip_or_read(f, t)
            if keep(k):
                out[k] = v
    return out
