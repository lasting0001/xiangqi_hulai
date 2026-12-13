#!/usr/bin/env python
"""采样层保真度测试：exe 实际落子分布 vs 模型公式的预测分布。

为什么需要它：换引擎（Duffish3 -> Pikafish）后最容易出的事不是协议坏了，而是
"参数改了但公式没跟上"——Δcp 尺度、先验权重、候选过滤只要有一处和文档不一致，
指标就会悄悄漂移，而协议测试一条都发现不了。

两条独立的线：

1) **公式线**：exe 每步都会在 stdout 打一行
   `info string bucket=t2 T=0.810 w_b=0.50 p=0.9559 ...`
   这里的 p 是它自己算出来的、被选中着法的概率。把它和 Python 侧按
   docs/技术说明.md §5（含 DeltaScale）算出的 p 对同一步着法比，应当逐位一致
   （容差 0.02）。

2) **采样线**：同一个局面换 Seed 跑 K 次，数 bestmove 频次，应当收敛到
   "每次报告的那个 p"的均值（容差 0.10，K=40 的噪声底约 0.08）。

为了让两条线可比，**每次采样前发 `ucinewgame`**。Pikafish 在 depth 8 上对
置换表状态很敏感：不清表时同一个局面重搜几次，首选着的 cp 会在 40~170 之间跳，
那是 TT 残留，不是我们要测的东西。生产环境里每个局面只搜一次，不存在这个噪声；
测试里清表是为了把「实现对不对」和「引擎抖不抖」分开。

用法：
    python tools/test_sampler_dist.py --exe dist_cs/hulai.exe --positions 10 --samples 40
"""
import argparse
import json
import math
import pickle
import queue
import subprocess
import sys
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))

from xq.board import Board, parse_uci  # noqa: E402

DATA = ROOT / "data"
ENGINE = ROOT / "引擎" / "Pikafish传统版" / "Pikafish传统版.exe"
DELTA_SCALE = 4.11          # 与 cs/Sampler.cs 的 DeltaScale 保持一致
MAX_DELTA = 300
MAX_MATE_DELTA = 1500
MATE_CP = 9000


def move_id(mv):
    f, t = parse_uci(mv)
    return f * 90 + t


class Proc:
    def __init__(self, cmd, cwd=None):
        self.p = subprocess.Popen(
            cmd, cwd=str(cwd) if cwd else None,
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            text=True, encoding="utf-8", errors="replace", bufsize=1,
        )
        self.q = queue.Queue()
        threading.Thread(target=self._pump, daemon=True).start()

    def _pump(self):
        try:
            for line in self.p.stdout:
                self.q.put(line.rstrip("\r\n"))
        except (ValueError, OSError):
            pass
        self.q.put(None)

    def send(self, cmd):
        self.p.stdin.write(cmd + "\n")
        self.p.stdin.flush()

    def until(self, pred, timeout=120):
        out = []
        end = time.time() + timeout
        while time.time() < end:
            try:
                line = self.q.get(timeout=max(0.01, end - time.time()))
            except queue.Empty:
                break
            if line is None:
                raise RuntimeError("process died")
            out.append(line)
            if pred(line):
                return out
        raise RuntimeError("timeout waiting (last: %s)" % (out[-3:] if out else None))

    def close(self):
        try:
            self.send("quit")
            self.p.wait(timeout=3)
        except Exception:                                  # noqa: BLE001
            try:
                self.p.kill()
            except Exception:                              # noqa: BLE001
                pass


def engine_candidates(eng, fen, depth, multipv):
    eng.send("ucinewgame")
    eng.send("setoption name MultiPV value %d" % multipv)
    eng.send("isready")
    eng.until(lambda l: l.startswith("readyok"))
    eng.send("position fen " + fen)
    eng.send("go depth %d" % depth)
    lines = eng.until(lambda l: l.startswith("bestmove"))
    best = {}
    for line in lines:
        if " score " not in line or " pv " not in line or " multipv " not in line:
            continue
        tok = line.split()
        mpv = int(tok[tok.index("multipv") + 1])
        si = tok.index("score")
        kind, val = tok[si + 1], tok[si + 2]
        if kind == "cp":
            cp = int(val)
        elif kind == "mate":
            m = int(val)
            cp = MATE_CP - abs(m) * 10 if m > 0 else -MATE_CP + abs(m) * 10
        else:
            continue
        best[mpv] = (tok[tok.index("pv") + 1], cp)
    return [best[k] for k in sorted(best)]


def expected(book, params, bucket, fen, cands):
    """与 cs/Sampler.cs 同一套公式，返回 {着法: p}。"""
    cps = [cp for _, cp in cands]
    best = max(cps)
    raw = [min(max(best - cp, 0), MAX_MATE_DELTA) for cp in cps]
    keep = [i for i, d in enumerate(raw) if d <= MAX_DELTA] or [0]
    p = params[bucket]
    T, tau, wb = p["T"], p["tau"], p["w_b"]
    we = 1.0 - wb
    counter = book.get(Board.from_fen(fen).hash) or {}
    has = bool(counter)
    total = sum(counter.values()) if has else 0
    z = []
    for i in keep:
        d = raw[i] * DELTA_SCALE
        if has:
            c = counter.get(move_id(cands[i][0]), 0)
            lb = math.log((c + 1.0) / (total + 1.0 * len(keep)))
            z.append((wb * lb - (we / tau) * d) / T)
        else:
            z.append((-(we / tau) * d) / T)
    m = max(z)
    ex = [math.exp(v - m) for v in z]
    s = sum(ex)
    return {cands[i][0]: v / s for i, v in zip(keep, ex)}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", default=str(ROOT / "dist_cs" / "hulai.exe"))
    ap.add_argument("--engine", default=str(ENGINE))
    ap.add_argument("--positions", type=int, default=10)
    ap.add_argument("--samples", type=int, default=40)
    ap.add_argument("--depth", type=int, default=8)
    ap.add_argument("--multipv", type=int, default=16)
    args = ap.parse_args()

    params = json.loads((DATA / "params.json").read_text(encoding="utf-8"))
    with open(DATA / "book.pkl", "rb") as f:
        book = pickle.load(f)["book"]

    pool = []
    with open(DATA / "heldout.jsonl", encoding="utf-8") as f:
        for line in f:
            o = json.loads(line)
            if o["bucket"] == "t2":
                pool.append(o)
    # 按局面均匀抽（而不是按游戏），保证 ply 覆盖开局->中局
    import random
    picks = random.Random(20261204).sample(pool, args.positions)

    eng = Proc([args.engine])
    eng.send("uci")
    eng.until(lambda l: l.startswith("uciok"))
    eng.send("setoption name Threads value 1")
    eng.send("isready")
    eng.until(lambda l: l.startswith("readyok"))

    exe = Proc([args.exe])
    exe.send("uci")
    exe.until(lambda l: l.startswith("uciok"))
    exe.send("setoption name Depth value %d" % args.depth)
    exe.send("setoption name MultiPV value %d" % args.multipv)
    exe.send("isready")
    exe.until(lambda l: l.startswith("readyok"))

    print("采样 %d 局面 × %d 次 = %d 步"
          % (len(picks), args.samples, len(picks) * args.samples))
    rows = []
    for n, o in enumerate(picks):
        cands = engine_candidates(eng, o["fen"], args.depth, args.multipv)
        model = expected(book, params, o["bucket"], o["fen"], cands)
        counts, ps = {}, {}
        for s in range(1, args.samples + 1):
            # 每次清表：把「引擎抖动」从「实现保真度」里剥出去
            exe.send("ucinewgame")
            exe.send("setoption name Seed value %d" % (s * 7919 % 999983))
            exe.send("position fen " + o["fen"])
            exe.send("go depth %d" % args.depth)
            lines = exe.until(lambda l: l.startswith("bestmove"))
            mv = [l for l in lines if l.startswith("bestmove")][0].split()[1]
            reported = None
            for l in lines:
                if l.startswith("info string") and " p=" in l:
                    reported = float(l.split(" p=")[1].split()[0])
            counts[mv] = counts.get(mv, 0) + 1
            ps.setdefault(mv, []).append(reported)
        obs = {k: v / float(args.samples) for k, v in counts.items()}
        mean_p = {k: sum(v) / len(v) for k, v in ps.items()}
        keys = set(obs) | set(mean_p)
        tv = 0.5 * sum(abs(obs.get(k, 0) - mean_p.get(k, 0)) for k in keys)
        argmax_o = max(obs, key=lambda k: obs[k])
        model_p = model.get(argmax_o, 0.0)
        rep_p = mean_p[argmax_o]
        freq = obs[argmax_o]
        rows.append({"fen": o["fen"], "tv": tv, "argmax": argmax_o,
                     "model_p": model_p, "reported": rep_p, "freq": freq})
        print("  #%02d 跟模型差 %+.3f（模型 %.3f / 自报 %.3f）  跟频次差 %+.3f（实测 %.3f）  %s"
              % (n, rep_p - model_p, model_p, rep_p, freq - rep_p, freq, argmax_o))

    eng.close()
    exe.close()

    d_model = sum(abs(r["reported"] - r["model_p"]) for r in rows) / len(rows)
    d_freq = sum(abs(r["freq"] - r["reported"]) for r in rows) / len(rows)
    tv_mean = sum(r["tv"] for r in rows) / len(rows)
    noise = math.sqrt(0.25 / args.samples)
    print("\n公式线：|自报 p − 模型 p| 均值 %.3f（容差 0.02）" % d_model)
    print("采样线：|频次 − 自报 p| 均值 %.3f（K=%d 噪声底约 %.3f，容差 0.10）"
          % (d_freq, args.samples, noise))
    print("分布 TV（频次 vs 自报）均值 %.3f" % tv_mean)

    ok = d_model < 0.02 and d_freq < 0.10 and tv_mean < 0.22
    print("\nDIST %s" % ("PASS" if ok else "FAIL"))
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
