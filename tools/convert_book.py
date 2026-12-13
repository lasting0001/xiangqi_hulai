#!/usr/bin/env python
"""把 Python 侧产物转成 C# 运行时能读的二进制，并生成黄金自检数据。

产物：
    data/book.bin        先验表（gzip 压缩的扁平数组，C# 用二分查找读）
    data/selftest.txt    黄金数据：Zobrist 已知答案 / 合法着列表 / 先验表命中

为什么要转：book.pkl 是 Python pickle，C# 无法解析；而且 dict-of-Counter 的
内存布局在 C# 里也很浪费。转成"排序键 + 偏移 + 平行数组"后，61,860 个局面
只占约 1.1 MB 常驻内存，查询是 Array.BinarySearch。

book.bin 格式（gzip 内层，全部小端）：
    char[8]  魔数 "HNBOOK1\\0"
    int32    局面数 N
    uint64[N]       排序后的 zobrist 键
    int32[N+1]      每个局面的着法区间 [off[i], off[i+1])
    uint16[M]       着法 id = from*90 + to
    uint32[M]       该着法的出现次数

用法：
    python tools/convert_book.py            # 转换 + 生成自检数据 + 回读校验
"""
import gzip
import json
import os
import pickle
import struct
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))

from xq.board import Board  # noqa: E402

DATA = ROOT / "data"
BOOK_PKL = DATA / "book.pkl"
BOOK_BIN = DATA / "book.bin"
SELFTEST = DATA / "selftest.txt"

MAGIC = b"HNBOOK1\x00"

# 与 test_engine.py 一致的关键局面，自检要覆盖到
FIXED_FENS = [
    "rnbakabnr/9/1c5c1/p1p1p1p1p/9/9/P1P1P1P1P/1C5C1/9/RNBAKABNR w - - 0 1",
    # 红先一步杀：车 a6-a9 将死
    "4k4/R8/9/R8/9/9/9/9/9/3K5 w - - 0 1",
    # 同一局面但黑方已被将死
    "R3k4/R8/9/9/9/9/9/9/9/3K5 b - - 0 1",
    # 重复禁令用例：黑方双车，唯一好棋是长将
    "4k4/9/9/5r3/9/9/9/9/1R7/R2K5 b - - 0 1",
    # 将帅照面（黑将 e9 / 红帅 e0 同线且中间无子，非法局面，仅测哈希与生成）
    "4k4/9/9/9/9/9/9/9/9/4K4 w - - 0 1",
]


def move_id(mv):
    from xq.board import parse_uci
    f, t = parse_uci(mv)
    return f * 90 + t


def id_to_move(mid):
    from xq.board import to_uci
    return to_uci(mid // 90, mid % 90)


def load_book():
    with open(BOOK_PKL, "rb") as f:
        d = pickle.load(f)
    return d["book"]


def write_book_bin(book):
    keys = sorted(book.keys())
    offs = [0]
    moves = []
    counts = []
    for k in keys:
        for mid, c in sorted(book[k].items()):
            moves.append(mid)
            counts.append(c)
        offs.append(len(moves))

    payload = bytearray()
    payload += MAGIC
    payload += struct.pack("<i", len(keys))
    payload += struct.pack("<%dQ" % len(keys), *keys)
    payload += struct.pack("<%di" % len(offs), *offs)
    payload += struct.pack("<%dH" % len(moves), *moves)
    payload += struct.pack("<%dI" % len(counts), *counts)

    raw = bytes(payload)
    with open(BOOK_BIN, "wb") as f:
        with gzip.GzipFile(fileobj=f, mode="wb", compresslevel=9, mtime=0) as gz:
            gz.write(raw)
    return raw, keys, offs, moves, counts


def read_back():
    """按 C# 的读法回读一遍，确认格式自洽。"""
    with gzip.open(BOOK_BIN, "rb") as f:
        blob = f.read()
    if blob[:8] != MAGIC:
        raise SystemExit("魔数不符")
    p = 8
    n = struct.unpack_from("<i", blob, p)[0]
    p += 4
    keys = list(struct.unpack_from("<%dQ" % n, blob, p))
    p += 8 * n
    offs = list(struct.unpack_from("<%dI" % (n + 1), blob, p))
    p += 4 * (n + 1)
    m = offs[-1]
    moves = list(struct.unpack_from("<%dH" % m, blob, p))
    p += 2 * m
    counts = list(struct.unpack_from("<%dI" % m, blob, p))
    p += 4 * m
    if p != len(blob):
        raise SystemExit("长度不符：读了 %d，实际 %d" % (p, len(blob)))
    return keys, offs, moves, counts


def verify(book, keys, offs, moves, counts):
    """逐局面比对 pickle 与二进制，任何一个计数不同就报错。"""
    if len(keys) != len(book):
        raise SystemExit("局面数不符")
    bad = 0
    for i, k in enumerate(keys):
        src = book[k]
        lo, hi = offs[i], offs[i + 1]
        got = {}
        for j in range(lo, hi):
            got[moves[j]] = counts[j]
        if got != dict(src):
            bad += 1
            if bad <= 3:
                print("  不一致 hash=%016x pickle=%r bin=%r" % (k, dict(src), got))
    if bad:
        raise SystemExit("有 %d 个局面不一致" % bad)
    print("  回读校验通过：%d 局面 / %d 着法条目" % (len(keys), len(moves)))


def build_selftest(book):
    lines = ["HULAISELFTEST\t1"]

    # 1) Zobrist 已知答案：C# 侧 MT19937 移植是否正确，全看这一项
    from xq import board as bmod
    first_piece = bmod._ZOB[("K", 0)]
    last_piece = bmod._ZOB[("p", 89)]
    lines.append("KAT\tK0\t%016x" % first_piece)
    lines.append("KAT\tp89\t%016x" % last_piece)
    lines.append("KAT\tside\t%016x" % bmod._ZOB_SIDE)

    # 2) 固定局面 + 留出局面：哈希 + 合法着列表
    fens = list(FIXED_FENS)
    seen = set(fens)
    held = DATA / "heldout.jsonl"
    picked = 0
    with open(held, "r", encoding="utf-8") as f:
        for line in f:
            rec = json.loads(line)
            fen = rec["fen"]
            if fen in seen:
                continue
            # 先优先挑"先验表里有的"，保证 BOK 段有足够样本
            if rec["id"] % 17 == 0:
                seen.add(fen)
                fens.append(fen)
                picked += 1
            if picked >= 24:
                break

    # 补几个先验表命中的局面（从 heldout 里按 hash 反查）
    extra = 0
    with open(held, "r", encoding="utf-8") as f:
        for line in f:
            rec = json.loads(line)
            fen = rec["fen"]
            if fen in seen:
                continue
            if Board.from_fen(fen).hash in book:
                seen.add(fen)
                fens.append(fen)
                extra += 1
            if extra >= 24:
                break

    n_book = 0
    for fen in fens:
        bd = Board.from_fen(fen)
        lines.append("ZOB\t%s\t%016x" % (fen, bd.hash))
        lines.append("MOV\t%s\t%s" % (fen, ",".join(sorted(bd.gen_moves()))))
        cnt = book.get(bd.hash)
        if cnt:
            n_book += 1
            pairs = ",".join("%s:%d" % (id_to_move(mid), c)
                             for mid, c in sorted(cnt.items()))
            lines.append("BOK\t%s\t%s" % (fen, pairs))

    SELFTEST.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    print("  自检数据：%d 个局面（其中 %d 个命中先验表）" % (len(fens), n_book))


def main():
    if not BOOK_PKL.exists():
        raise SystemExit(
            "缺少 %s。它是 Python 版（v1.5）的拟合产物，已随 v2.0 移出 main；\n"
            "需要重新生成请切到 python-runtime 分支跑 python -m xq.dataset。" % BOOK_PKL)
    print("读取 %s ..." % BOOK_PKL)
    book = load_book()
    print("  %d 个局面" % len(book))

    print("写出 %s ..." % BOOK_BIN)
    raw, keys, offs, moves, counts = write_book_bin(book)
    print("  原始 %d 字节 → 压缩后 %d 字节" % (len(raw), BOOK_BIN.stat().st_size))

    print("回读校验 ...")
    k2, o2, m2, c2 = read_back()
    verify(book, k2, o2, m2, c2)

    print("生成 %s ..." % SELFTEST)
    build_selftest(book)
    print("完成")


if __name__ == "__main__":
    main()
