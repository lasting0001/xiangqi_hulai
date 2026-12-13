#!/usr/bin/env python
"""留出集验收 + 换引擎尺度标定：同一批局面上，两个打分引擎差多少。

复现 docs/技术说明.md §4 的三个指标（采样匹配 / argmax top-1 / top-3），
并给出「换引擎后 Δcp 要乘多少才等价」的定量答案。

为什么需要这一步：模型里的 τ（63~78）是在 Duffish3 的 cp 尺度上拟合的。
`logit = (w_b·log p_book − (w_e/τ)·Δcp)/T` 里的 Δcp 直接进指数，
换一台打分量纲不同的引擎，等于偷偷改了 τ——所以要先量，再决定补不补。

尺度系数的定义与选法（与 cs/Sampler.cs 的 DeltaScale 一致）：

    Δcp_eff = Δcp_engine × delta_scale

delta_scale 不拍常数，也不用人类着法，只由「分布熵对齐」定：在同一批局面上，
令本引擎着法分布的平均熵等于参考引擎（Duffish3 v2.0.8 标定版）的平均熵。
熵只跟"这台引擎把候选分得多开"有关，跟人类实际走哪步无关——所以拿它定系数
不会污染后面报告的吻合度指标。

用法：
    python tools/eval_heldout.py --engine Duffish3 --per-bucket 400
    python tools/eval_heldout.py --engine Pikafish --compare Duffish3 --per-bucket 400
    python tools/eval_heldout.py --engine Pikafish --delta-scale 4.11 --per-bucket 10032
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
HELDOUT = DATA / "heldout.jsonl"
PARAMS = DATA / "params.json"

ENGINES = {
    "Duffish3": ROOT / "引擎" / "Duffish3" / "Duffish3_bmi2.exe",
    "Pikafish": ROOT / "引擎" / "Pikafish传统版" / "Pikafish传统版.exe",
}
MPV = {"Duffish3": 8, "Pikafish": 16}
DEPTH = {"Duffish3": 6, "Pikafish": 8}

MAX_DELTA = 300          # Δ > 300cp 的候选整体剔除（保险丝，按引擎原始 cp 判）
MAX_MATE_DELTA = 1500
MATE_CP = 9000


def move_id(mv):
    f, t = parse_uci(mv)
    return f * 90 + t


class Uci:
    def __init__(self, exe, multipv=8):
        self.exe = str(exe)
        self.p = subprocess.Popen(
            [self.exe], cwd=str(Path(self.exe).parent),
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            text=True, encoding="utf-8", errors="replace", bufsize=1,
        )
        self.q = queue.Queue()
        threading.Thread(target=self._pump, daemon=True).start()
        self.send("uci")
        self.wait("uciok", 30)
        self.send("setoption name Threads value 1")
        self.send("setoption name Hash value 128")
        self.send("setoption name MultiPV value %d" % multipv)
        self.send("isready")
        self.wait("readyok", 30)
        self._t = 0.0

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

    def wait(self, token, timeout):
        end = time.time() + timeout
        while time.time() < end:
            try:
                line = self.q.get(timeout=max(0.01, end - time.time()))
            except queue.Empty:
                break
            if line is None:
                raise RuntimeError("engine died")
            if line.startswith(token):
                return line
        raise RuntimeError("engine timeout waiting " + token)

    def probe(self, fen, depth):
        """跑一次 MultiPV 分析，返回 [(move, cp), ...]（按引擎排名）。"""
        t0 = time.time()
        self.send("position fen " + fen)
        self.send("go depth %d" % depth)
        best = {}
        while True:
            try:
                line = self.q.get(timeout=180)
            except queue.Empty:
                raise RuntimeError("engine timeout: " + fen)
            if line is None:
                raise RuntimeError("engine died: " + fen)
            if line.startswith("bestmove"):
                break
            if " score " not in line or " pv " not in line or " multipv " not in line:
                continue
            tok = line.split()
            try:
                mpv = int(tok[tok.index("multipv") + 1])
                si = tok.index("score")
                kind, val = tok[si + 1], tok[si + 2]
                mv = tok[tok.index("pv") + 1]
            except (ValueError, IndexError):
                continue
            if kind == "mate":
                m = int(val)
                cp = MATE_CP - abs(m) * 10 if m > 0 else -MATE_CP + abs(m) * 10
            elif kind == "cp":
                cp = int(val)
            else:
                continue
            best[mpv] = (mv, cp)
        self._t += time.time() - t0
        return [best[k] for k in sorted(best)]

    def close(self):
        try:
            self.send("quit")
            self.p.wait(timeout=3)
        except Exception:                                  # noqa: BLE001
            try:
                self.p.kill()
            except Exception:                              # noqa: BLE001
                pass


def sample_rows(n_per_bucket, buckets):
    pool = {b: [] for b in buckets}
    with open(HELDOUT, encoding="utf-8") as f:
        for line in f:
            obj = json.loads(line)
            if obj["bucket"] in pool:
                pool[obj["bucket"]].append(obj)
    out = []
    for b in buckets:
        sub = pool[b]
        if len(sub) > n_per_bucket:
            stride = len(sub) / float(n_per_bucket)
            sub = [sub[int(i * stride)] for i in range(n_per_bucket)]
        out.append((b, sub))
    return out


def prep(rows, book):
    """预取每条的 (bucket, human, book_counter, cands, raw deltas)。"""
    out = []
    for r in rows:
        counter = book.get(Board.from_fen(r["fen"]).hash) or {}
        cps = [cp for _, cp in r["cands"]]
        best = max(cps)
        raw = [min(max(best - cp, 0), MAX_MATE_DELTA) for cp in cps]
        out.append((r["bucket"], r["human"], counter, r["cands"], raw))
    return out


def distribution(params, rec, delta_scale):
    bucket, human, counter, cands, raw = rec
    keep = [i for i, d in enumerate(raw) if d <= MAX_DELTA] or [0]
    p = params[bucket]
    T, tau, wb = p["T"], p["tau"], p["w_b"]
    we = 1.0 - wb
    total = sum(counter.values()) if counter else 0
    z = []
    for i in keep:
        d = raw[i] * delta_scale
        if counter:
            c = counter.get(move_id(cands[i][0]), 0)
            lb = math.log((c + 1.0) / (total + 1.0 * len(keep)))
            z.append((wb * lb - (we / tau) * d) / T)
        else:
            z.append((-(we / tau) * d) / T)
    m = max(z)
    ex = [math.exp(v - m) for v in z]
    s = sum(ex)
    return [cands[i][0] for i in keep], [v / s for v in ex]


def metrics(prepped, params, delta_scale, bucket=None):
    H = Ep = 0.0
    t1 = t3 = cov = bn = n = 0
    for rec in prepped:
        if bucket and rec[0] != bucket:
            continue
        moves, pr = distribution(params, rec, delta_scale)
        H -= sum(p * math.log(p) for p in pr)
        h = rec[1]
        Ep += pr[moves.index(h)] if h in moves else 0.0
        order = sorted(range(len(pr)), key=lambda i: -pr[i])
        t1 += 1 if moves[order[0]] == h else 0
        t3 += 1 if h in [moves[i] for i in order[:3]] else 0
        cov += 1 if h in [c for c, _ in rec[3]] else 0
        bn += 1 if rec[2] else 0
        n += 1
    return {"n": n, "H": H / n, "p": Ep / n, "top1": t1 / n, "top3": t3 / n,
            "cov": cov / n, "book": bn / n}


def show(title, m):
    print("\n%s  n=%d" % (title, m["n"]))
    for b in ("t1", "t2", "t3"):
        if b in m:
            r = m[b]
            print("  %s  n=%4d  采样匹配 %5.1f%%  top1 %5.1f%%  top3 %5.1f%%"
                  "  候选覆盖 %5.1f%%  先验覆盖 %5.1f%%"
                  % (b, r["n"], r["p"] * 100, r["top1"] * 100, r["top3"] * 100,
                     r["cov"] * 100, r["book"] * 100))
    a = m["all"]
    print("  平均        采样匹配 %5.1f%%  top1 %5.1f%%  top3 %5.1f%%  熵 %.3f"
          % (a["p"] * 100, a["top1"] * 100, a["top3"] * 100, a["H"]))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--engine", default="Pikafish", choices=sorted(ENGINES))
    ap.add_argument("--exe", default=None, help="直接指定引擎 exe（覆盖 --engine）")
    ap.add_argument("--compare", default=None, choices=sorted(ENGINES),
                    help="参考引擎：用它反解 delta_scale")
    ap.add_argument("--per-bucket", type=int, default=600)
    ap.add_argument("--depth", type=int, default=None)
    ap.add_argument("--multipv", type=int, default=None)
    ap.add_argument("--delta-scale", type=float, default=None,
                    help="Δcp 放大倍数；不给且没 --compare 时用 1")
    ap.add_argument("--buckets", default="t1,t2,t3")
    ap.add_argument("--json", default=None, help="结果写成 json")
    args = ap.parse_args()

    exe = Path(args.exe) if args.exe else ENGINES[args.engine]
    if not exe.exists():
        raise SystemExit("找不到引擎: %s" % exe)
    depth = args.depth or DEPTH.get(args.engine, 6)
    mpv = args.multipv or MPV.get(args.engine, 8)
    buckets = args.buckets.split(",")
    params = json.loads(PARAMS.read_text(encoding="utf-8"))
    with open(DATA / "book.pkl", "rb") as f:
        book = pickle.load(f)["book"]
    groups = sample_rows(args.per_bucket, buckets)

    def collect(engine_exe, tag, n_mpv):
        eng = Uci(engine_exe, n_mpv)
        rows = []
        t0 = time.time()
        for b, group in groups:
            for obj in group:
                rows.append({"bucket": b, "human": obj["human"], "fen": obj["fen"],
                             "cands": eng.probe(obj["fen"], depth)})
        eng.close()
        print("  [%s] %d 局面，用时 %.1fs" % (tag, len(rows), time.time() - t0))
        return prep(rows, book)

    print("引擎 %s  depth %d  MultiPV %d  每桶 %d 局面"
          % (exe.name, depth, mpv, args.per_bucket))
    print("-" * 78)
    mine = collect(exe, exe.stem, mpv)

    result = {"engine": exe.name, "depth": depth, "multipv": mpv,
              "per_bucket": args.per_bucket}

    ref = None
    ref_m = None
    if args.compare:
        ref_exe = ENGINES[args.compare]
        ref = collect(ref_exe, args.compare, MPV.get(args.compare, 8))
        ref_m = metrics(ref, params, 1.0)
        ref_m["buckets"] = {b: metrics(ref, params, 1.0, b) for b in buckets}
        result["reference"] = {"name": args.compare, "metrics": ref_m}

    scale = args.delta_scale
    if scale is None and ref is not None:
        target = ref_m["H"]
        lo, hi = 0.1, 20.0
        for _ in range(50):
            mid = (lo + hi) / 2
            if metrics(mine, params, mid)["H"] > target:
                lo = mid
            else:
                hi = mid
        scale = round((lo + hi) / 2, 2)
        print("\n熵对齐：参考熵 %.3f -> delta_scale = %.2f" % (target, scale))
    if scale is None:
        scale = 1.0

    m = metrics(mine, params, scale)
    m["all"] = m
    m["buckets"] = {b: metrics(mine, params, scale, b) for b in buckets}
    if ref_m is not None:
        ref_m["all"] = ref_m
        show("[%s] 参考（delta_scale=1）" % args.compare, ref_m)
    show("[%s] delta_scale=%.2f" % (exe.stem, scale), m)
    result.update({"delta_scale": scale, "metrics": m})

    if args.json:
        Path(args.json).write_text(json.dumps(result, ensure_ascii=False, indent=2),
                                   encoding="utf-8")
        print("\n写出 %s" % args.json)
    return 0


if __name__ == "__main__":
    sys.exit(main())
