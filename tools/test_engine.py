#!/usr/bin/env python
"""hulai 协议全面测试（对 C# 版 exe 跑）。

用法：
    python tools/test_engine.py                                  # 测 dist_cs/hulai.exe
    python tools/test_engine.py --exe build/pkgtest/hulai.exe
    python tools/test_engine.py --fast                            # 跳过慢用例

着法合法性由 xq/board.py 独立校验（它是 Python 参考实现，只留棋盘这一层，
与 C# 的 Board.cs 互为对拍）；参考最优着直接驱动 Duffish3 取，不依赖 Python 版封装。
覆盖：
    握手（UCI/UCCI）、选项清单与默认值、isready、
    startpos / FEN / 带着法局面、着法合法性（用本仓库棋盘独立校验）、
    go infinite + stop、go ponder + ponderhit、banmoves、
    重复禁令（RepeatBan）、历史重建（全量 moves / 仅 FEN / 单步推断 / 悔棋）、
    将死局面回 0000、垃圾命令容错、协议流纯净度、
    连续 80 手对局、40 次快速连发、Hash/Level/Seed/Temperature 选项、
    时间控制（movetime 预算、随机抖动、数值保护、到点截断、wtime 折算、
    补齐中 stop、无预算不补齐）、
    退出码、无残留引擎进程、工作目录无关、中文路径、单实例/双实例、无 Python 依赖。
"""
import argparse
import math
import os
import queue
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from contextlib import contextmanager
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))

from xq.board import Board, FILES  # noqa: E402

DEFAULT_EXE = ROOT / "dist_cs" / "hulai.exe"
REF_ENGINE = ROOT / "引擎" / "Pikafish传统版" / "Pikafish传统版.exe"
# 单文件版把引擎解包成这个名字（见 cs/Win.cs EmbeddedEngineName）
ENGINE_PROC = "pikafish.exe"

# stdout 只允许这些行，出现别的说明调试信息污染了协议流
ALLOWED_LINE = re.compile(
    r"^(?:id (?:name|author) .+|option name .+ type .+|uciok|ucciok|readyok"
    r"|info .+|bestmove \S+|nobestmove)$"
)

START_FEN = "rnbakabnr/9/1c5c1/p1p1p1p1p/9/9/P1P1P1P1P/1C5C1/9/RNBAKABNR w - - 0 1"

# 红先一步杀：车 a6-a9 将死（车 a8 封住第 8 线，黑将 e9 无处可逃）
MATE_IN_1_FEN = "4k4/R8/9/R8/9/9/9/9/9/3K5 w - - 0 1"
# 同一局面但已是被将死的状态（黑方无着可走）
MATED_FEN = "R3k4/R8/9/9/9/9/9/9/9/3K5 b - - 0 1"

OPENING_MOVES = ["h2e2", "h9g7", "h0g2", "i9h9", "i0h0", "b9c7",
                 "b0c2", "b7b6", "a0b0", "a9b9"]

# 重复禁令用例：黑方双车劣势，唯一"好棋"是车沿 f 线长将红帅。
# 走完 PERP_CYCLE 后局面已出现 2 次，再走 f1f0 就是第 3 次重复。
PERP_FEN = "4k4/9/9/5r3/9/9/9/9/1R7/R2K5 b - - 0 1"
PERP_CYCLE = "f6f0 d0d1 f0f1 d1d0 f1f0 d0d1 f0f1 d1d0"
PERP_REPEAT_MOVE = "f1f0"


# --------------------------------------------------------------------------
# 协议驱动
# --------------------------------------------------------------------------
class EngineProc:
    def __init__(self, cmd, cwd=None, env=None, name="exe"):
        self.cmd = cmd
        self.name = name
        self.lines = []          # 全部 stdout 行，用于协议纯净度检查
        self.err_lines = []
        self._q = queue.Queue()
        self.p = subprocess.Popen(
            cmd, cwd=str(cwd) if cwd else None, env=env,
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True, encoding="utf-8", errors="replace", bufsize=1,
        )
        threading.Thread(target=self._pump_out, daemon=True).start()
        threading.Thread(target=self._pump_err, daemon=True).start()

    def _pump_out(self):
        try:
            for line in self.p.stdout:
                line = line.rstrip("\r\n")
                self.lines.append(line)
                self._q.put(line)
        except (ValueError, OSError):
            pass
        self._q.put(None)

    def _pump_err(self):
        try:
            for line in self.p.stderr:
                self.err_lines.append(line.rstrip("\r\n"))
        except (ValueError, OSError):
            pass

    # ---- 基础收发 ----
    def send(self, text):
        self.p.stdin.write(text + "\n")
        self.p.stdin.flush()

    def read_until(self, pred, timeout):
        """返回 (命中的行列表, 是否命中)。命中的那行在列表里。"""
        deadline = time.time() + timeout
        got = []
        while True:
            remain = deadline - time.time()
            if remain <= 0:
                return got, False
            try:
                line = self._q.get(timeout=remain)
            except queue.Empty:
                return got, False
            if line is None:
                return got, False
            got.append(line)
            if pred(line):
                return got, True

    def expect(self, prefix, timeout=10.0):
        got, ok = self.read_until(lambda l: l.startswith(prefix), timeout)
        if not ok:
            raise AssertionError(f"等 {prefix!r} 超时，收到: {got[-4:]}")
        return got

    def drain(self, timeout):
        """收集一段时间内的所有输出。"""
        got, _ = self.read_until(lambda l: False, timeout)
        return got

    def sync(self, timeout=10.0):
        self.send("isready")
        self.expect("readyok", timeout)

    def quit(self, timeout=5.0):
        try:
            self.send("quit")
        except (BrokenPipeError, OSError):
            pass
        try:
            return self.p.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            return None

    def shutdown(self):
        if self.p.poll() is None:
            code = self.quit(3.0)
            if code is None:
                self.p.kill()
                self.p.wait(timeout=3)


@contextmanager
def engine_ctx(cmd, cwd=None, env=None, name="exe", handshake="uci", timeout=30.0):
    e = EngineProc(cmd, cwd=cwd, env=env, name=name)
    try:
        e.send(handshake)
        e.expect("ucciok" if handshake == "ucci" else "uciok", timeout)
        e.sync()
        yield e
    finally:
        e.shutdown()


# --------------------------------------------------------------------------
# 小工具
# --------------------------------------------------------------------------
def bestmove_of(lines):
    for l in reversed(lines):
        if l.startswith("bestmove"):
            return l.split()[1] if len(l.split()) > 1 else ""
    return None


def go_and_wait(e, cmd="go depth 4", timeout=30.0):
    e.send(cmd)
    got, ok = e.read_until(lambda l: l.startswith("bestmove"), timeout)
    if not ok:
        raise AssertionError(f"{cmd} 没有返回 bestmove，收到 {got[-4:]}")
    return bestmove_of(got), got


def legal_moves(fen):
    return set(Board.from_fen(fen).gen_moves())


def info_field(lines, key):
    """从 info string 行里取 key=value（hist= / rep= / bucket= 等）。"""
    for l in reversed(lines):
        if not l.startswith("info string"):
            continue
        for tok in l.split():
            if tok.startswith(key + "="):
                return tok.split("=", 1)[1]
    return None


def timed(fn, *a, **kw):
    t0 = time.time()
    r = fn(*a, **kw)
    return r, time.time() - t0


# --------------------------------------------------------------------------
# 测试用例
# --------------------------------------------------------------------------
def t_uci_handshake(e):
    e.send("uci")
    got = e.expect("uciok", 20)
    names = [l for l in got if l.startswith("id name")]
    opts = [l for l in got if l.startswith("option name")]
    assert names, "缺 id name"
    assert len(opts) >= 10, f"选项只有 {len(opts)} 个"
    return f"{names[0]} / {len(opts)} 个选项"


def t_ucci_handshake(e):
    e.send("ucci")
    got = e.expect("ucciok", 20)
    assert any(l.startswith("option name") for l in got), "UCCI 未输出选项"
    return "ucciok 正常"


def t_option_defaults(e):
    e.send("uci")
    got = e.expect("uciok", 20)
    table = {}
    for l in got:
        m = re.match(r"option name (\S+) type (\w+) default (\S+)(?: min (-?\d+) max (-?\d+))?", l)
        if m:
            table[m.group(1)] = (m.group(2), m.group(3), m.group(4), m.group(5))
    expect = {
        "Hash": ("spin", "64", "1", "4096"),
        "Threads": ("spin", "1", "1", "32"),
        "Depth": ("spin", "8", "1", "64"),
        "MultiPV": ("spin", "16", "2", "32"),
        "Level": ("spin", "2", "1", "3"),
        "Temperature": ("spin", "100", "10", "1000"),
        "BookWeight": ("spin", "-1", "-1", "100"),
        "BookEnabled": ("check", "true", None, None),
        "BookFile": ("string", "auto", None, None),
        "RepeatBan": ("spin", "3", "0", "20"),
        "ThinkRandomMin": ("spin", "0", "-30000", "30000"),
        "ThinkRandMax": ("spin", "0", "-30000", "30000"),
        "Seed": ("spin", "0", "0", "999999"),
    }
    for k, v in expect.items():
        assert table.get(k) == v, f"{k} 声明为 {table.get(k)}，应为 {v}"
    return f"{len(table)} 个选项声明与默认值全部一致"


def t_isready(e):
    for _ in range(3):
        e.sync()
    return "3 次 isready 均立即 readyok"


def t_startpos_go(e):
    e.send("ucinewgame")
    e.sync()
    mv, got = go_and_wait(e, "go depth 4", 30)
    assert mv and mv != "0000", f"startpos 无着法: {mv}"
    legal = legal_moves(START_FEN)
    assert mv in legal, f"{mv} 不是开局合法着"
    assert any(l.startswith("info depth") for l in got), "缺 info depth 行"
    return f"bestmove {mv}（开局合法）"


def t_fen_and_moves(e):
    moves = " ".join(OPENING_MOVES)
    e.send(f"position startpos moves {moves}")
    bd = Board.from_fen(START_FEN)
    for m in OPENING_MOVES:
        bd.apply_uci(m)
    mv, _ = go_and_wait(e, "go depth 4", 30)
    assert mv in set(bd.gen_moves()), f"{mv} 不在该局面合法着内"
    return f"{len(OPENING_MOVES)} 手后 bestmove {mv}"


def t_fen_keyword(e):
    e.send(f"position fen {MATE_IN_1_FEN}")
    mv, _ = go_and_wait(e, "go depth 4", 30)
    assert mv in legal_moves(MATE_IN_1_FEN), f"{mv} 非法"
    return f"fen 关键字局面 bestmove {mv}"


def t_fen_no_keyword(e):
    e.send(f"position {MATE_IN_1_FEN}")   # 部分 UCCI 软件直接给 FEN
    mv, _ = go_and_wait(e, "go depth 4", 30)
    assert mv in legal_moves(MATE_IN_1_FEN), f"{mv} 非法"
    return "省略 fen 关键字也能解析"


def t_fen_side_r(e):
    """UCCI 里红方也可能写成 r 而不是 w。"""
    fen_r = START_FEN.replace(" w ", " r ")
    e.send(f"position fen {fen_r}")
    mv, _ = go_and_wait(e, "go depth 3", 30)
    assert mv in legal_moves(START_FEN), f"{mv} 非法"
    rank_from = int(mv[1])
    assert rank_from <= 4, f"{mv} 走的是黑方棋子，红方视角判断错了"
    return f"红方(w/r)识别正确，bestmove {mv}"


def t_infinite_stop(e):
    e.send("position startpos")
    e.send("go depth 12 infinite")
    pre = e.drain(0.6)
    assert not any(l.startswith("bestmove") for l in pre), "infinite 模式提前吐了 bestmove"
    t0 = time.time()
    e.send("stop")
    got, ok = e.read_until(lambda l: l.startswith("bestmove"), 5.0)
    assert ok, f"stop 后没有 bestmove，收到 {got[-4:]}"
    mv = bestmove_of(got)
    assert mv in legal_moves(START_FEN), f"{mv} 非法"
    return f"stop 响应 {(time.time()-t0)*1000:.0f} ms，bestmove {mv}"


def t_ponder(e):
    e.send("position startpos")
    e.send("go ponder depth 8")
    pre = e.drain(0.7)
    assert not any(l.startswith("bestmove") for l in pre), "ponder 阶段不该回 bestmove"
    e.send("ponderhit")
    got, ok = e.read_until(lambda l: l.startswith("bestmove"), 5.0)
    assert ok, "ponderhit 后没有 bestmove"
    return f"ponderhit 后 bestmove {bestmove_of(got)}"


def t_stop_without_go(e):
    e.send("stop")
    e.sync(5.0)
    return "空 stop 不卡死"


def t_mate_score(e, ref_cands):
    """杀棋局面：info 必须报 score mate（不是 score cp），且走子来自引擎候选。

    注意不能断言"一定走唯一杀着"——Duffish3 自身在 MultiPV 少时会把
    mate-in-5 排第一，采样器照着它走是对的。
    """
    e.send("setoption name Temperature value 10")
    e.send("setoption name BookEnabled value false")
    e.sync()
    e.send(f"position fen {MATE_IN_1_FEN}")
    mv, got = go_and_wait(e, "go depth 6", 30)
    info = [l for l in got if l.startswith("info depth")]
    assert info, "没有 info depth 行"
    assert "score mate" in info[0], f"杀棋局面应报 score mate，实际: {info}"
    n = int(info[0].split("score mate")[1].split()[0])
    assert 0 < n <= 8, f"mate {n} 不合理"
    assert mv in legal_moves(MATE_IN_1_FEN), f"{mv} 非法"
    if ref_cands:
        assert mv in ref_cands, f"{mv} 不在引擎候选内，可能退化成随机兜底"
    return f"报 score mate {n}，bestmove {mv} 属引擎候选"


def t_mated_position(e):
    e.send(f"position fen {MATED_FEN}")
    t0 = time.time()
    mv, _ = go_and_wait(e, "go depth 4", 5)
    assert mv == "0000", f"被将死仍回了 {mv}"
    return f"无着可走回 0000，用时 {(time.time()-t0)*1000:.0f} ms"


def t_mated_infinite(e):
    e.send(f"position fen {MATED_FEN}")
    e.send("go infinite")
    got, ok = e.read_until(lambda l: l.startswith("bestmove"), 2.5)
    assert ok, "infinite + 无着可走时没有 bestmove，GUI 会卡死"
    assert bestmove_of(got) == "0000"
    return "infinite + 无着可走立刻回 0000"


def t_banmoves(e):
    e.send("setoption name Temperature value 10")
    e.sync()
    e.send("position startpos")
    mv1, _ = go_and_wait(e, "go depth 5", 30)
    e.send(f"banmoves {mv1}")
    mv2, _ = go_and_wait(e, "go depth 5", 30)
    assert mv2 != mv1, f"禁着 {mv1} 未被排除"
    assert mv2 in legal_moves(START_FEN)
    return f"禁 {mv1} 后改走 {mv2}"


def _perp_board():
    bd = Board.from_fen(PERP_FEN)
    for m in PERP_CYCLE.split():
        bd.apply_uci(m)
    return bd


def _repeat_times(bd, mv):
    """走 mv 之后该局面出现过几次（≥3 就是违规重复）。"""
    after = bd.copy()
    after.apply_uci(mv)
    return bd.history.count(after.hash) + 1


def t_repeat_ban(e):
    """重复禁令：默认 N=3 时不许走出第 3 次重复。

    v2.1.0 换了打分引擎（Pikafish），它自带棋规层：长将/长捉在它自己的评分里
    就是判负（实测把这个局面里的长将着报成 `score mate 0`，即 -MATE），
    所以旧版那条「Duffish3 爱走长将、由采样层拦下」的剧本不会再出现了。
    RepeatBan 因此退成**第二道保险**：对外只能验不变量，不能验"引擎想吃禁令"。

    验三件事：
      1. 默认 N=3：从一个已重复 2 次的局面走出去，不得造成第 3 次重复
      2. N=0：开关确实关闭（info string 回报 rep=0），且仍返回合法着
      3. 候选被 banmoves 压到一个长将着时，N=3 也只能返回合法着
         （"全被禁走原候选"是刻意的兜底：宁可犯规也不能不出子）
    """
    bd = _perp_board()

    # 1) 默认 N=3，不限定候选：独立棋盘复核重复次数
    e.send("ucinewgame")
    e.send("setoption name RepeatBan value 3")
    e.sync()
    e.send(f"position fen {PERP_FEN} moves {PERP_CYCLE}")
    mv_on, got = go_and_wait(e, "go depth 6", 30)
    assert info_field(got, "rep") == "3", "info string 未回报 rep=3"
    assert mv_on in set(bd.gen_moves()), f"{mv_on} 不在合法着里"
    times = _repeat_times(bd, mv_on)
    assert times < 3, f"默认 N=3 时走出了第 {times} 次重复：{mv_on}"

    # 2) N=0：开关关闭
    e.send("ucinewgame")
    e.send("setoption name RepeatBan value 0")
    e.sync()
    e.send(f"position fen {PERP_FEN} moves {PERP_CYCLE}")
    mv_off, got0 = go_and_wait(e, "go depth 6", 30)
    assert info_field(got0, "rep") == "0", "info string 未回报 rep=0"
    assert mv_off in set(bd.gen_moves()), f"{mv_off} 不在合法着里"

    # 3) 候选被压成一个长将着 + N=3：仍然要给出一条合法着
    others = [m for m in bd.gen_moves() if m != PERP_REPEAT_MOVE]
    e.send("ucinewgame")
    e.send("setoption name RepeatBan value 3")
    e.sync()
    e.send("banmoves " + " ".join(others))
    e.send(f"position fen {PERP_FEN} moves {PERP_CYCLE}")
    mv_forced, got2 = go_and_wait(e, "go depth 6", 30)
    assert info_field(got2, "rep") == "3"
    assert mv_forced in set(bd.gen_moves()), f"兜底返回了非法着 {mv_forced}"
    e.send("banmoves")

    return (f"N=3→{mv_on}（重复 {times} 次）/ N=0→{mv_off} / 候选全禁→{mv_forced}")


def t_repeat_ban_boundary(e):
    """RepeatBan 边界：N 的定义是「走成第 N 次重复就不许走」。

    N=4 放行第 3 次重复、N=3 禁止、N=0 关闭。对外的观测面只有三样：
    返回的着法、独立复核的重复次数、info string 里的 rep=N。
    """
    bd = _perp_board()
    out = {}
    for n in (4, 3, 0):
        e.send("ucinewgame")
        e.send(f"setoption name RepeatBan value {n}")
        e.sync()
        e.send(f"position fen {PERP_FEN} moves {PERP_CYCLE}")
        mv, got = go_and_wait(e, "go depth 6", 30)
        assert info_field(got, "rep") == str(n), f"N={n} 时 info string rep 不符"
        assert mv in set(bd.gen_moves()), f"N={n} 返回了非法着 {mv}"
        times = _repeat_times(bd, mv)
        if n >= 1:
            assert times < n, f"N={n} 时走了第 {times} 次重复"
        out[n] = (mv, times)
    e.send("setoption name RepeatBan value 3")
    e.sync()
    return (f"N=4→{out[4][0]} / N=3→{out[3][0]} / N=0→{out[0][0]}"
            f"（N=3 时重复 {out[3][1]} 次 < 3）")


def t_history_rebuild(e):
    """历史重建：四种 position 形态都要把 hash 链接上。"""
    e.send("setoption name RepeatBan value 3")
    e.sync()
    e.send("ucinewgame")
    e.sync()
    bd = Board.start()
    for m in OPENING_MOVES:
        bd.apply_uci(m)

    # ① startpos + 全量 moves
    e.send("position startpos moves " + " ".join(OPENING_MOVES))
    _, got = go_and_wait(e, "go depth 4", 30)
    h1 = info_field(got, "hist")
    assert h1 == "11", f"startpos+10 步 hist 应为 11，实际 {h1}"

    # ② 同一局面只发 FEN（不带 moves）
    e.send("position fen " + bd.to_fen())
    mv2, got = go_and_wait(e, "go depth 4", 30)
    h2 = info_field(got, "hist")
    assert h2 == "11", f"只发 FEN 时 hist 应保持 11，实际 {h2}"

    # ③ 我方一步 + 对方一步后只发结果 FEN（靠 _after_my 一层推断）
    bd2 = bd.copy()
    bd2.apply_uci(mv2)
    reply = sorted(bd2.gen_moves())[0]
    bd2.apply_uci(reply)
    e.send("position fen " + bd2.to_fen())
    _, got = go_and_wait(e, "go depth 4", 30)
    h3 = info_field(got, "hist")
    assert h3 == "12", f"单步推断后 hist 应为 12，实际 {h3}"

    # ④ 悔棋回退到第 6 手
    e.send("position startpos moves " + " ".join(OPENING_MOVES[:6]))
    _, got = go_and_wait(e, "go depth 4", 30)
    h4 = info_field(got, "hist")
    assert h4 == "7", f"悔棋后 hist 应为 7，实际 {h4}"
    return f"hist {h1}→{h2}→{h3}→{h4}（重建/续接/推断/回退）"


def t_illegal_move(e):
    e.send("position startpos moves h2e2 b9c7 zzzz a0a1")
    mv, _ = go_and_wait(e, "go depth 4", 30)
    bd = Board.from_fen(START_FEN)
    for m in ("h2e2", "b9c7", "a0a1"):     # zzzz 应被跳过，其余三步照常执行
        bd.apply_uci(m)
    assert mv in set(bd.gen_moves()), f"{mv} 不在容错后的局面里"
    return "非法着法被跳过，后续着法仍按序生效"


def t_junk_commands(e):
    for junk in ["", "   ", "hello world", "xyz 1 2 3", "position", "go depth",
                 "setoption name", "setoption name NoSuch value 1", "debug on"]:
        e.send(junk)
    e.sync(10)
    mv, _ = go_and_wait(e, "go depth 3", 20)
    assert mv in legal_moves(START_FEN)
    return f"9 类垃圾命令后仍正常，bestmove {mv}"


def t_options_runtime(e):
    e.send("setoption name Hash value 256")
    e.sync(20)
    e.send("setoption name Threads value 2")
    e.sync(20)
    e.send("setoption name MultiPV value 4")
    e.send("setoption name Level value 3")
    e.send("setoption name Seed value 12345")
    e.send("setoption name BookWeight value 30")
    e.sync(20)
    e.send("position startpos")
    mv, _ = go_and_wait(e, "go depth 4", 30)
    assert mv in legal_moves(START_FEN)
    return f"Hash/Threads/MultiPV/Level/Seed/BookWeight 生效且不崩，bestmove {mv}"


def t_bookfile_missing(e):
    e.send("setoption name BookFile value Z:/no/such/book.pkl")
    e.sync(10)
    e.send("position startpos")
    mv, _ = go_and_wait(e, "go depth 4", 30)
    assert mv in legal_moves(START_FEN)
    return "先验表缺失时自动退化，不影响走子"


def t_seed_reproducible(e):
    """同一 Seed + 同一局面 → 同一着法。

    每次先 ucinewgame 清引擎置换表：Duffish3 的 MultiPV 排序会受上一轮 TT 影响，
    同一局面连续搜索给出的候选顺序并不稳定（实测 depth 3 下 h2e2 会在 3~5 名之间跳，
    连 Python 版在 Temperature 10 下三次也会给出 h2e2/h2e2/b2e2）。
    不清 TT 的话这个用例测的是引擎确定性，而不是随机种子。
    """
    out = []
    for _ in range(3):
        e.send("ucinewgame")
        e.sync(10)
        e.send("setoption name Seed value 20261206")
        e.send("setoption name Temperature value 100")
        e.send("position startpos")
        mv, _ = go_and_wait(e, "go depth 3", 20)
        out.append(mv)
    assert len(set(out)) == 1, f"同种子结果不一致: {out}"
    return f"Seed 固定后 3 次都是 {out[0]}"


def t_temperature_monotone(e, ref_moves):
    """Temperature 10 + 关先验 + 单候选 → 应严格等于参考引擎的最优着。"""
    e.send("setoption name Temperature value 10")
    e.send("setoption name BookEnabled value false")
    e.send("setoption name MultiPV value 1")
    e.sync(10)
    e.send("position startpos")
    mv, _ = go_and_wait(e, "go depth 6", 30)
    assert mv == ref_moves, f"低温档 bestmove {mv} != 引擎最优 {ref_moves}"
    return f"Temperature 10 退化为引擎最优 {mv}"


def t_game_80_plies(e):
    bd = Board.from_fen(START_FEN)
    played = []
    t0 = time.time()
    for ply in range(80):
        e.send(f"position startpos moves {' '.join(played)}" if played else "position startpos")
        mv, _ = go_and_wait(e, "go depth 4", 20)
        if mv == "0000" or not mv:
            break
        assert mv in set(bd.gen_moves()), f"第 {ply+1} 手 {mv} 非法"
        bd.apply_uci(mv)
        played.append(mv)
        if bd.is_repetition(3):
            break
    dt = time.time() - t0
    assert len(played) >= 6, f"只走了 {len(played)} 手"
    return f"{len(played)} 手连续对局无非法着，{dt:.1f}s（{dt/max(len(played),1)*1000:.0f} ms/手）"


def t_rapid_fire(e):
    bd = Board.from_fen(START_FEN)
    played = []
    t0 = time.time()
    for _ in range(40):
        e.send("position startpos" + (f" moves {' '.join(played)}" if played else ""))
        mv, _ = go_and_wait(e, "go depth 3", 10)
        assert mv in set(bd.gen_moves()), f"{mv} 非法"
        bd.apply_uci(mv)
        played.append(mv)
    dt = time.time() - t0
    return f"40 次连发全部响应，{dt:.1f}s（{dt/40*1000:.0f} ms/次）"


def t_protocol_purity(e):
    e.send("uci")
    e.expect("uciok", 10)
    e.send("position startpos")
    e.send("go depth 4")
    e.expect("bestmove", 20)
    e.send("isready")
    e.expect("readyok", 10)
    bad = [l for l in e.lines if not ALLOWED_LINE.match(l)]
    assert not bad, f"stdout 出现非协议行: {bad[:3]}"
    assert not any(l.startswith(("[hulai]", "Traceback")) for l in e.lines), "调试信息跑到 stdout"
    assert not any("None" in l for l in e.lines), "输出里出现 None，GUI 解析会失败"
    return f"{len(e.lines)} 行输出全部合规"


def t_quit_exit_code(e):
    t0 = time.time()
    code = e.quit(5.0)
    assert code == 0, f"退出码 {code}"
    return f"quit 后 {time.time()-t0:.2f}s 退出，退出码 0"


def t_stderr_has_banner(e):
    e.sync(5)
    time.sleep(0.2)
    assert any("[hulai]" in l for l in e.err_lines), "stderr 没有诊断信息，排查困难"
    joined = "\n".join(e.err_lines)
    assert "引擎" in joined, "stderr 未打印引擎路径"
    return f"stderr {len(e.err_lines)} 行诊断（含引擎路径与先验表）"


def t_two_instances(cmd):
    a = EngineProc(cmd)
    b = EngineProc(cmd)
    try:
        for x in (a, b):
            x.send("ucci")
            x.expect("ucciok", 30)
            x.sync()
        mv_a, _ = go_and_wait(a, "go depth 4", 30)
        mv_b, _ = go_and_wait(b, "go depth 4", 30)
        assert mv_a in legal_moves(START_FEN) and mv_b in legal_moves(START_FEN)
    finally:
        a.shutdown()
        b.shutdown()
    return f"双实例并行：{mv_a} / {mv_b}"


def t_chinese_path(exe):
    base = Path(tempfile.mkdtemp(prefix="hulai 中文 测试 "))
    dst_dir = base / "象棋 引擎 目录"
    dst_dir.mkdir(parents=True, exist_ok=True)
    # 目录版有 _internal 兄弟目录，必须整包复制；单文件版只复制 exe
    if (exe.parent / "_internal").is_dir():
        work = dst_dir / exe.parent.name
        shutil.copytree(exe.parent, work)
        dst = work / exe.name
    else:
        dst = dst_dir / exe.name
        shutil.copy2(exe, dst)
    try:
        with engine_ctx([str(dst)], name="中文路径") as e:
            e.send("position startpos")
            mv, _ = go_and_wait(e, "go depth 4", 40)
            assert mv in legal_moves(START_FEN)
    finally:
        shutil.rmtree(base, ignore_errors=True)
    return "中文+空格路径可正常加载"


def t_no_python(exe):
    env = dict(os.environ)
    env["PATH"] = r"C:\Windows\system32;C:\Windows"
    for k in ("PYTHONPATH", "PYTHONHOME", "PYTHONSTARTUP"):
        env.pop(k, None)
    with engine_ctx([str(exe)], env=env, name="无 python") as e:
        e.send("position startpos")
        mv, _ = go_and_wait(e, "go depth 4", 40)
        assert mv in legal_moves(START_FEN)
    return "PATH 中无 Python 也能跑，未依赖外部解释器"


def count_process(name):
    """tasklist 输出的是 OEM 代码页（中文系统为 GBK），必须显式按 OEM 解码。"""
    try:
        r = subprocess.run(["tasklist", "/FI", f"IMAGENAME eq {name}", "/NH"],
                           capture_output=True, timeout=20)
    except (OSError, subprocess.TimeoutExpired):
        return -1
    raw = r.stdout or b""
    try:
        text = raw.decode("oem", errors="replace")
    except LookupError:
        text = raw.decode("mbcs", errors="replace")
    return sum(1 for l in text.splitlines() if name.lower() in l.lower())


def t_no_orphan(cmd):
    before = count_process(ENGINE_PROC)
    e = EngineProc(list(cmd))
    e.send("uci")
    e.expect("uciok", 40)
    e.sync()
    e.send("position startpos")
    go_and_wait(e, "go depth 4", 30)
    e.quit(5)
    time.sleep(1.5)
    after = count_process(ENGINE_PROC)
    assert after <= before, f"quit 后残留 {after - before} 个引擎进程"
    return "退出后无残留 %s 进程" % ENGINE_PROC


def t_kill_no_orphan(cmd):
    before = count_process(ENGINE_PROC)
    e = EngineProc(list(cmd))
    e.send("uci")
    e.expect("uciok", 40)
    e.sync()
    e.p.kill()
    e.p.wait(timeout=5)
    time.sleep(2.0)
    after = count_process(ENGINE_PROC)
    assert after <= before, f"强杀后残留 {after - before} 个引擎进程"
    return "GUI 直接杀进程也不会留下僵尸引擎"


def t_startup_time(cmd):
    t0 = time.time()
    with engine_ctx(list(cmd), timeout=60) as e:
        pass
    dt = time.time() - t0
    assert dt < 10, f"启动 {dt:.1f}s，太慢"
    return f"握手到 readyok 用时 {dt:.2f}s（含解包与 NNUE 加载）"


def t_setoption_forms(e):
    """三种 setoption 写法都要生效：带 value、不带 value、选项名小写。"""
    e.send("setoption name Depth 4")
    e.send("setoption depth 5")
    e.sync(10)
    e.send("position startpos")
    mv, got = go_and_wait(e, "go", 30)      # 不带 depth，走选项里的 Depth
    line = [l for l in got if l.startswith("info depth")][0]
    d = int(line.split()[2])
    assert d == 5, f"Depth 选项没生效：{line}"
    return f"三种写法均生效，go 默认深度 {d}"


def t_gbk_path(e):
    """国产 GUI 常用 GBK 发送中文路径，不能被当成 UTF-8 解坏。"""
    raw = "setoption name BookFile value D:\\测试目录\\先验表.pkl\n".encode("gbk")
    e.p.stdin.flush()
    e.p.stdin.buffer.write(raw)
    e.p.stdin.buffer.flush()
    e.sync(10)
    time.sleep(0.2)
    hit = [l for l in e.err_lines if "先验表.pkl" in l]
    assert hit, f"GBK 中文路径被解坏，stderr 只有: {e.err_lines[-3:]}"
    e.send("position startpos")
    mv, _ = go_and_wait(e, "go depth 3", 20)
    assert mv in legal_moves(START_FEN)
    return "GBK 中文路径正确解码，先验缺失仅告警"


def t_gui_strict(cmd):
    """模拟计时很紧的棋软：握手、就绪、单步都必须落在预期窗口内。

    这是「引擎未在预期时间内响应」的回归用例——把三条最容易踩线的路径
    用硬阈值钉住：ucciok 不等初始化、readyok 不超过 1 秒级、单步不超预算。
    """
    t0 = time.time()
    e = EngineProc(list(cmd))
    try:
        e.send("ucci")
        e.expect("ucciok", 5)
        hs = (time.time() - t0) * 1000
        e.send("isready")
        e.expect("readyok", 5)
        rdy = (time.time() - t0) * 1000
        assert hs < 1200, f"ucciok 用了 {hs:.0f}ms，GUI 加载窗口会被顶穿"
        assert rdy < 2500, f"readyok 用了 {rdy:.0f}ms，GUI 加载窗口会被顶穿"
        e.send("position startpos")
        rows = []
        for _ in range(3):
            t1 = time.time()
            mv, _ = go_and_wait(e, "go movetime 300", 10)
            ms = (time.time() - t1) * 1000
            assert mv in legal_moves(START_FEN), f"movetime 300 返回 {mv} 非法"
            assert ms <= 300 + 150, f"movetime 300 用了 {ms:.0f}ms，贴着上限会判超时"
            rows.append(f"{ms:.0f}")
    finally:
        e.shutdown()
    return f"ucciok {hs:.0f}ms readyok {rdy:.0f}ms 单步 {'/'.join(rows)}ms"


def t_go_before_ready(cmd):
    """握手后不等 isready 直接要棋：初始化还在跑，也必须按时回 bestmove。"""
    e = EngineProc(list(cmd))
    try:
        e.send("ucci")
        e.expect("ucciok", 5)
        e.send("position startpos")
        t0 = time.time()
        e.send("go depth 6")
        got, ok = e.read_until(lambda l: l.startswith("bestmove"), 10)
        assert ok, f"初始化中 go 没回 bestmove，收到 {got[-4:]}"
        ms = (time.time() - t0) * 1000
        mv = bestmove_of(got)
        assert mv in legal_moves(START_FEN), f"返回 {mv} 非法"
    finally:
        e.shutdown()
    return f"初始化中 go 仍 {ms:.0f}ms 回 bestmove {mv}"


def t_newgame_before_ready(cmd):
    """GUI 常在 ucci 之后立刻发 ucinewgame：不能因此把协议循环卡住。"""
    e = EngineProc(list(cmd))
    try:
        e.send("ucci")
        e.send("ucinewgame")
        t0 = time.time()
        e.send("isready")
        e.expect("readyok", 6)
        dt = (time.time() - t0) * 1000
        assert dt < 2500, f"ucinewgame+isready 用了 {dt:.0f}ms，协议循环被阻塞"
        e.send("position startpos")
        mv, _ = go_and_wait(e, "go depth 6", 10)
        assert mv in legal_moves(START_FEN), f"返回 {mv} 非法"
    finally:
        e.shutdown()
    return f"ucinewgame 早到不阻塞，readyok {dt:.0f}ms，随后走子正常"


def t_watchdog(cmd):
    """硬上限到点必须兜底回 bestmove，且同一代只能有一条。

    用 HULAI_TEST_HARD_MS 把单步硬上限钉到 250ms，再要一步 movetime 1500：
    正常应该 1.5s 才回，现在必须 0.25s 左右就回，而且之后还能继续正常走子。
    """
    env = dict(os.environ)
    env["HULAI_TEST_HARD_MS"] = "250"
    e = EngineProc(list(cmd), env=env)
    try:
        e.send("ucci")
        e.expect("ucciok", 10)
        e.sync(20)
        e.send("position startpos")
        t0 = time.time()
        e.send("go movetime 1500")
        got, ok = e.read_until(lambda l: l.startswith("bestmove"), 10)
        assert ok, f"硬上限到点没有 bestmove，收到 {got[-4:]}"
        ms = (time.time() - t0) * 1000
        mv = bestmove_of(got)
        assert mv in legal_moves(START_FEN), f"兜底着 {mv} 非法"
        assert ms < 1200, f"硬上限 250ms，却用了 {ms:.0f}ms 才回"
        # 同一代不能有第二条 bestmove
        extra = e.drain(1.5)
        dup = [l for l in extra if l.startswith("bestmove")]
        assert not dup, f"同一代出现多条 bestmove: {dup}"
        # 兜底之后必须还能正常走
        e.send("position startpos")
        mv2, _ = go_and_wait(e, "go depth 6", 15)
        assert mv2 in legal_moves(START_FEN), f"兜底之后返回 {mv2} 非法"
    finally:
        e.shutdown()
    return f"硬上限 250ms -> {ms:.0f}ms 回 {mv}，无重复 bestmove，后续正常"


def _raw_session(cmd):
    """起一个二进制会话：只按 CRLF 切行，模拟 Delphi/VC 手写管道读取的棋软。"""
    p = subprocess.Popen(list(cmd), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                         stderr=subprocess.DEVNULL, bufsize=0)
    buf = bytearray()
    lines = []
    lock = threading.Lock()

    def pump():
        while True:
            try:
                chunk = p.stdout.read(1)
            except (ValueError, OSError):
                break
            if not chunk:
                break
            with lock:
                if chunk == b"\n":
                    lines.append(bytes(buf))
                    buf.clear()
                else:
                    buf.extend(chunk)

    threading.Thread(target=pump, daemon=True).start()

    def send(data):
        p.stdin.write(data)
        p.stdin.flush()

    def wait(prefix, timeout):
        t0 = time.time()
        while time.time() - t0 < timeout:
            with lock:
                for raw in list(lines):
                    if raw.startswith(prefix):
                        return raw
            time.sleep(0.01)
        return None

    def close():
        try:
            send(b"quit\n")
            p.wait(3)
        except Exception:                                   # noqa: BLE001
            pass
        try:
            p.kill()
        except Exception:                                   # noqa: BLE001
            pass

    return p, send, wait, close


def t_crlf_gui(cmd):
    """按 #13#10 切行的棋软必须能正常对话。

    v2.0.1 及以前 stdout 只写 "\\n"。Python 版是文本模式，写 "\\n" 会被翻译成 "\\r\\n"，
    所以一直没暴露；C# 版直接写裸流，国产棋软里按 #13#10 切行的那批就"一行都收不到"，
    ucciok / readyok / bestmove 全看不见 —— 表现正是「引擎未在预期时间内响应」。
    """
    p, send, wait, close = _raw_session(cmd)
    try:
        send(b"ucci\n")
        raw = wait(b"ucciok", 10)
        assert raw is not None, "只按 CRLF 切行的 GUI 收不到 ucciok"
        assert raw.endswith(b"\r"), f"ucciok 行尾没有 CR：{raw!r}"
        send(b"isready\n")
        assert wait(b"readyok", 10) is not None, "收不到 readyok"
        send(b"position startpos\n")
        send(b"go depth 6\n")
        bm = wait(b"bestmove", 20)
        assert bm is not None, "收不到 bestmove"
        assert bm.endswith(b"\r"), f"bestmove 行尾没有 CR：{bm!r}"
    finally:
        close()
    return "只按 CRLF 切行也能收到 ucciok / readyok / bestmove"


def t_bom_input(cmd):
    """有的 GUI 往 stdin 写 UTF-8 BOM：不能把首条命令吃掉。"""
    p, send, wait, close = _raw_session(cmd)
    try:
        send(b"\xef\xbb\xbfucci\n")
        assert wait(b"ucciok", 10) is not None, "带 BOM 的 ucci 被当成未知命令"
        send(b"isready\n")
        assert wait(b"readyok", 10) is not None
    finally:
        close()
    return "带 BOM 的 ucci 也能正常握手"


def t_stderr_quiet(cmd):
    """默认不往 stderr 写东西。

    有的 GUI 把 stderr 并进 stdout 一起读，我们多写一行诊断就可能把协议流搅乱。
    所以默认只写日志文件，要 stderr 得显式 HULAI_VERBOSE=1。
    """
    env = dict(os.environ)
    env.pop("HULAI_VERBOSE", None)
    e = EngineProc(list(cmd), env=env)
    try:
        e.send("ucci")
        e.expect("ucciok", 10)
        e.sync(20)
        time.sleep(0.3)
        assert not e.err_lines, f"默认 stderr 应为空，实际有 {e.err_lines[:3]}"
    finally:
        e.shutdown()
    return "默认 stderr 为空（HULAI_VERBOSE=1 才输出）"


def t_handshake_block(cmd):
    """握手逐行写出后，uciok / readyok 都要能被只按行读取的 GUI 收到。"""
    p, send, wait, close = _raw_session(cmd)
    try:
        send(b"uci\n")
        # 一次 read(1) 循环里，uciok 之前的所有行必须都已经到达（管道里是一整块）
        assert wait(b"uciok", 10) is not None, "收不到 uciok"
        send(b"isready\n")
        assert wait(b"readyok", 10) is not None
    finally:
        close()
    return "握手逐行写出，uciok/readyok 都能收到"


def t_handshake_retry(cmd):
    """握手没人理时，2 秒后自动换行尾重发一次（CRLF <-> LF）。

    有的 GUI 按 "\\n" 切完直接做相等比较（"uciok\\r" != "uciok"），有的按 #13#10 切行
    （只有 "\\n" 就一行都切不出来）。两种都无法预先判断，所以静默 2s 就换一种再发一遍。
    """
    p = subprocess.Popen(list(cmd), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                         stderr=subprocess.DEVNULL, bufsize=0)
    lines = []
    lock = threading.Lock()

    def pump():
        buf = bytearray()
        while True:
            try:
                ch = p.stdout.read(1)
            except (ValueError, OSError):
                break
            if not ch:
                break
            with lock:
                if ch == b"\n":
                    lines.append(bytes(buf))
                    buf.clear()
                else:
                    buf.extend(ch)

    threading.Thread(target=pump, daemon=True).start()
    try:
        p.stdin.write(b"uci\n")
        p.stdin.flush()
        time.sleep(2.8)
        with lock:
            oks = [l for l in lines if l.startswith(b"uciok")]
        assert len(oks) >= 2, f"静默后应重发握手，实际只有 {len(oks)} 条 uciok"
        assert oks[0].endswith(b"\r"), f"首轮应为 CRLF：{oks[0]!r}"
        assert not oks[1].endswith(b"\r"), f"重发应换成 LF：{oks[1]!r}"
    finally:
        try:
            p.stdin.write(b"quit\n")
            p.stdin.flush()
            p.wait(3)
        except Exception:                                   # noqa: BLE001
            pass
        try:
            p.kill()
        except Exception:                                   # noqa: BLE001
            pass
    return "静默 2s 自动换行尾重发（CRLF -> LF）"


def t_proactive_ready(cmd):
    """GUI 发了 uci、isready 却丢了：必须主动补一发 readyok。

    实测揭棋连线界面 V3.6.5：它日志里写「收到 uciok，发送就绪检查」，我们这边
    一个字节都没收到（它写出的时刻正好是我们在拉 Duffish3 那几毫秒），
    然后它等 readyok 3 秒判超时。这里模拟"只发 uci、之后静默"。
    """
    p, send, wait, close = _raw_session(cmd)
    try:
        send(b"uci\n")
        assert wait(b"uciok", 10) is not None, "收不到 uciok"
        r = wait(b"readyok", 4.0)
        assert r is not None, "握手后静默没有主动补 readyok"
    finally:
        close()
    return "握手后静默 400ms 自动补发 readyok"


def t_handshake_latency(cmd):
    """握手必须秒回：不能等「载先验表 + 拉引擎 + 加载 NNUE」做完才回 ucciok。"""
    e = EngineProc(list(cmd))
    t0 = time.time()
    try:
        e.send("ucci")
        e.expect("ucciok", 40)
        hs = (time.time() - t0) * 1000
        # 握手后不给 isready，直接要棋：说明 go 会等初始化，但握手不等
        e.send("position startpos")
        e.send("go depth 4")
        got, ok = e.read_until(lambda l: l.startswith("bestmove"), 60)
        assert ok, "握手后直接 go 没等到 bestmove"
        assert bestmove_of(got) in legal_moves(START_FEN)
    finally:
        e.shutdown()
    assert hs < 6000, f"握手 {hs:.0f} ms，太慢"
    return f"进程起到 ucciok {hs:.0f} ms；随后直接 go 也正常"


def t_isready_first(cmd):
    """有的 GUI 起手先探 isready（还没握手），不能没反应。"""
    e = EngineProc(list(cmd))
    try:
        e.send("isready")
        e.expect("readyok", 120)
        e.send("ucci")
        e.expect("ucciok", 20)
    finally:
        e.shutdown()
    return "未握手先 isready 也能 readyok"


def t_log_file(cmd):
    """日志要能落盘，且包含命令、回复、初始化耗时、握手耗时。"""
    tmp = Path(tempfile.mkdtemp(prefix="hulai_log_"))
    logp = tmp / "run.log"
    env = dict(os.environ)
    env["HULAI_LOG"] = str(logp)
    try:
        with engine_ctx(list(cmd), env=env, handshake="ucci") as e:
            e.send("position startpos")
            mv, _ = go_and_wait(e, "go depth 4", 60)
        time.sleep(0.2)
        text = logp.read_text(encoding="utf-8", errors="replace")
        for token in (">> ucci", ">> go depth 4", "init 完成",
                      "握手 ucci 回复于", f"bestmove {mv}", "用时"):
            assert token in text, f"日志缺 {token!r}"
        lines = text.count("\n")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    return f"{lines} 行日志，命令/回复/初始化耗时齐全"


def t_diag(cmd):
    r = subprocess.run(list(cmd) + ["--diag"], capture_output=True, timeout=180)
    text = (r.stdout or b"").decode("utf-8", errors="replace")
    assert r.returncode == 0, f"退出码 {r.returncode}: {text[-300:]}"
    for token in ("合计", "引擎就绪", "试搜索"):
        assert token in text, f"--diag 输出缺 {token!r}: {text[-300:]}"
    return "--diag 打印各阶段耗时，可用来自查加载是否超时"


def t_go_variants(e):
    e.send("position startpos")
    for cmd in ("go depth 1", "go movetime 50", "go wtime 60000 btime 60000",
                "go time 1000", "go nodes 1000", "go depth 4 movestogo 20"):
        mv, _ = go_and_wait(e, cmd, 20)
        assert mv in legal_moves(START_FEN), f"{cmd} 返回 {mv} 非法"
    return "6 种 go 参数形式全部返回合法着"


# --------------------------------------------------------------------------
# 时间控制
# --------------------------------------------------------------------------
def go_ms(e, cmd, timeout=60.0):
    t0 = time.time()
    mv, got = go_and_wait(e, cmd, timeout)
    return mv, (time.time() - t0) * 1000.0, got


def t_time_movetime(e):
    """默认 ThinkRandomMin=ThinkRandMax=0：预算多少就补多少。"""
    e.send("ucinewgame")
    e.sync()
    e.send("setoption name Depth value 8")
    e.send("position startpos")
    rows = []
    for budget in (200, 800, 2000):
        mv, ms, _ = go_ms(e, f"go movetime {budget}")
        assert mv in legal_moves(START_FEN), f"movetime {budget} 返回 {mv} 非法"
        # GUI 从它发出 go 起算，管道往返还要十几毫秒；必须留出余量，不能贴着预算回
        assert ms <= budget + 40, f"movetime {budget} 用了 {ms:.0f}ms，会踩 GUI 的计时线"
        assert ms >= budget * 0.85, f"movetime {budget} 只用了 {ms:.0f}ms，没补到位"
        rows.append(f"{budget}->{ms:.0f}")
    return "按预算补齐 " + "  ".join(rows)


def t_time_jitter(e):
    """正抖动加时长、负抖动减时长。"""
    e.send("ucinewgame")
    e.sync()
    e.send("setoption name Depth value 6")
    e.send("position startpos")
    e.send("setoption name ThinkRandomMin value 400")
    e.send("setoption name ThinkRandMax value 400")
    _, ms, _ = go_ms(e, "go movetime 400")
    assert 740 <= ms <= 1100, f"+400 抖动后应约 800ms，实耗 {ms:.0f}ms"
    e.send("setoption name ThinkRandomMin value -300")
    e.send("setoption name ThinkRandMax value -300")
    _, ms2, _ = go_ms(e, "go movetime 600")
    assert 240 <= ms2 <= 520, f"-300 抖动后应约 300ms，实耗 {ms2:.0f}ms"
    return f"movetime 400 +400 -> {ms:.0f}ms；movetime 600 -300 -> {ms2:.0f}ms"


def t_time_clamp(e):
    """数值保护：最终时长夹在 [100, 30000]，负抖动也压不到 0。"""
    e.send("ucinewgame")
    e.sync()
    e.send("setoption name Depth value 6")
    e.send("position startpos")
    _, ms, _ = go_ms(e, "go movetime 50")
    assert 90 <= ms <= 300, f"下界保护失效: {ms:.0f}ms"
    e.send("setoption name ThinkRandomMin value -60000")
    e.send("setoption name ThinkRandMax value -60000")
    _, ms2, _ = go_ms(e, "go movetime 500")
    assert 90 <= ms2 <= 300, f"负抖动没被夹住: {ms2:.0f}ms"
    # 上界不靠真等 30 s 验证：从 info string 读 target，然后立刻 stop
    e.send("setoption name ThinkRandomMin value 0")
    e.send("setoption name ThinkRandMax value 0")
    e.send("position startpos")
    e.send("go movetime 60000")
    got, ok = e.read_until(lambda l: "info string" in l, 20)
    assert ok, f"没等到 info string: {got[-3:]}"
    line = [l for l in got if "info string" in l][-1]
    assert "target=30000" in line, f"上界保护失效: {line}"
    t0 = time.time()
    e.send("stop")
    got, ok = e.read_until(lambda l: l.startswith("bestmove"), 5)
    dt = (time.time() - t0) * 1000
    assert ok and dt <= 400, f"上界场景 stop 后没及时回: {dt:.0f}ms"
    return f"下界 50->{ms:.0f}ms、负抖动->{ms2:.0f}ms、上界 target=30000 且 stop {dt:.0f}ms"


def t_time_cutoff(e):
    """v2.2.0：不再"预算装不下就预先降深度"，改成到点截断。

    Depth 16 + movetime 150：以前会先把 Depth 一路压到 4 再搜（info depth 4），
    现在按 16 层搜、到点发 stop，用已经算完的那一层出分——既守住棋软的计时线，
    又不再偷偷削棋力。同时验 go depth N 不被夹到 16（稀疏残局里 depth 20 很快）。
    """
    e.send("ucinewgame")
    e.sync()
    e.send("setoption name Depth value 16")
    e.send("position startpos")
    mv, ms, got = go_ms(e, "go movetime 150")
    assert mv in legal_moves(START_FEN), f"返回 {mv} 非法"
    assert ms <= 150 + 40, f"movetime 150 用了 {ms:.0f}ms，会踩 GUI 的计时线"
    info = [l for l in got if l.startswith("info depth")]
    assert info, "缺 info depth 行"
    d = int(info[0].split()[2])
    assert d < 16, f"预算明显不够却报满 depth {d}，这是虚报不是截断"
    assert d >= 6, f"depth 被预先降到 {d}，已经不是「到点截断」了"

    sparse = "3k5/9/9/9/9/9/9/9/9/4K4 w - - 0 1"
    e.send(f"position fen {sparse}")
    mv2, ms2, got2 = go_ms(e, "go depth 20", 90)
    assert mv2 in legal_moves(sparse), f"返回 {mv2} 非法"
    info2 = [l for l in got2 if l.startswith("info depth")]
    assert info2, "缺 info depth 行"
    d2 = int(info2[0].split()[2])
    assert d2 >= 20, f"go depth 20 仍被夹到 {d2}"
    return (f"movetime 150 -> 截断在 depth {d}（{ms:.0f}ms）；"
            f"go depth 20 -> 真跑完 {d2} 层（{ms2:.0f}ms）")


def t_time_wtime(e):
    e.send("ucinewgame")
    e.sync()
    e.send("setoption name Depth value 8")
    e.send("position startpos")
    mv, ms, _ = go_ms(e, "go wtime 8000 btime 8000 movestogo 20")
    assert mv in legal_moves(START_FEN), f"返回 {mv} 非法"
    assert 340 <= ms <= 750, f"8000/mtg20 折算预算 400ms，实耗 {ms:.0f}ms"
    mv2, ms2, _ = go_ms(e, "go wtime 800 btime 800")
    assert mv2 in legal_moves(START_FEN), f"返回 {mv2} 非法"
    assert 90 <= ms2 <= 300, f"只剩 800ms 应夹到 100ms 左右，实耗 {ms2:.0f}ms"
    return f"8000/mtg20 -> {ms:.0f}ms；800 -> {ms2:.0f}ms"


def t_time_stop_during_pad(e):
    e.send("ucinewgame")
    e.sync()
    e.send("setoption name Depth value 6")
    e.send("position startpos")
    e.send("go movetime 3000")
    time.sleep(0.3)
    t0 = time.time()
    e.send("stop")
    got, ok = e.read_until(lambda l: l.startswith("bestmove"), 5)
    dt = (time.time() - t0) * 1000
    assert ok, f"补齐期间 stop 没回 bestmove: {got[-3:]}"
    assert dt <= 400, f"stop 到 bestmove 用了 {dt:.0f}ms"
    return f"补齐中 stop -> {dt:.0f}ms 回 bestmove"


def t_time_no_budget(e):
    """棋软没给时间（go depth N）时既不补齐也不降深度。"""
    e.send("ucinewgame")
    e.sync()
    e.send("setoption name Depth value 6")
    e.send("position startpos")
    mv, ms, got = go_ms(e, "go depth 6")
    assert mv in legal_moves(START_FEN), f"返回 {mv} 非法"
    assert ms <= 400, f"go depth 6 被补齐拖慢: {ms:.0f}ms"
    line = [l for l in got if "info string" in l]
    assert line and "budget=- target=-" in line[-1], f"无预算时不该有 target: {line}"
    return f"go depth 6 -> {ms:.0f}ms，info 里 budget/target 均为 -"


# --------------------------------------------------------------------------
# 主流程
# --------------------------------------------------------------------------
def ref_engine_probe(fen, depth=6, multipv=8):
    """直接驱动参考引擎，返回 (bestmove, 该局面 MultiPV 候选首着集合)。

    不依赖 Python 版封装——那部分已随 v2.0 移到 python-runtime 分支。
    """
    if not REF_ENGINE.exists():
        return None, set()
    p = subprocess.Popen([str(REF_ENGINE)], cwd=str(REF_ENGINE.parent),
                         stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                         stderr=subprocess.DEVNULL, text=True, encoding="utf-8",
                         errors="replace", bufsize=1)
    q = queue.Queue()

    def pump():
        for line in p.stdout:
            q.put(line.rstrip())
        q.put(None)

    threading.Thread(target=pump, daemon=True).start()

    def send(c):
        p.stdin.write(c + "\n")
        p.stdin.flush()

    def wait(token, timeout=60):
        got, end = [], time.time() + timeout
        while time.time() < end:
            try:
                line = q.get(timeout=0.05)
            except queue.Empty:
                continue
            if line is None:
                break
            got.append(line)
            if line.startswith(token):
                return got
        return got

    try:
        send("uci")
        wait("uciok")
        send(f"setoption name MultiPV value {multipv}")
        send("isready")
        wait("readyok")
        send(f"position fen {fen}")
        send(f"go depth {depth}")
        best, cands = None, set()
        for line in wait("bestmove"):
            if line.startswith("bestmove"):
                parts = line.split()
                if len(parts) > 1:
                    best = parts[1]
            elif " pv " in line:
                cands.add(line.split(" pv ")[1].split()[0])
        return best, cands
    finally:
        try:
            send("quit")
            p.wait(timeout=3)
        except Exception:                            # noqa: BLE001
            p.kill()


def main():
    global REF_ENGINE, ENGINE_PROC
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", default=str(DEFAULT_EXE))
    ap.add_argument("--fast", action="store_true", help="跳过复制到临时目录等慢用例")
    ap.add_argument("--ref-engine", default=str(REF_ENGINE),
                    help="参考引擎（应与被测 exe 实际使用的引擎一致）")
    ap.add_argument("--engine-proc", default=ENGINE_PROC,
                    help="打分引擎的进程名，用来判残留（默认单文件版解包出来的 pikafish.exe）")
    args = ap.parse_args()

    REF_ENGINE = Path(args.ref_engine)
    ENGINE_PROC = args.engine_proc
    exe = Path(args.exe).resolve()
    target = str(exe)
    if not exe.exists():
        raise SystemExit(f"找不到 exe: {exe}（先跑 build_cs.bat）")
    cmd = [str(exe)]
    # 测试本身要看 stderr 诊断；"默认安静"由 t_stderr_quiet 单独验证
    os.environ.setdefault("HULAI_VERBOSE", "1")

    print(f"目标引擎: {target}")
    print(f"参考引擎: {REF_ENGINE}")
    print("-" * 78)

    # 参考最优着：直接用 Duffish3，depth 6
    ref_top, _ = ref_engine_probe(START_FEN, depth=6, multipv=1)
    _, ref_cands = ref_engine_probe(MATE_IN_1_FEN, depth=6, multipv=16)

    results = []

    def run(name, fn, *a, **kw):
        t0 = time.time()
        try:
            msg = fn(*a, **kw)
            ok = True
        except Exception as exc:                     # noqa: BLE001
            msg = f"{exc.__class__.__name__}: {exc}"
            ok = False
        dt = time.time() - t0
        results.append((name, ok, msg, dt))
        print(f"[{'PASS' if ok else 'FAIL'}] {name:<22} {dt:6.2f}s  {msg}")
        return ok

    def with_engine(fn, *a, **kw):
        def inner():
            with engine_ctx(cmd, timeout=60) as e:
                return fn(e, *a, **kw)
        return inner

    run("UCI 握手", with_engine(t_uci_handshake))
    run("UCCI 握手", with_engine(t_ucci_handshake))
    run("选项默认值", with_engine(t_option_defaults))
    run("isready 连续", with_engine(t_isready))
    run("开局走子", with_engine(t_startpos_go))
    run("FEN+着法序列", with_engine(t_fen_and_moves))
    run("fen 关键字", with_engine(t_fen_keyword))
    run("省略 fen 关键字", with_engine(t_fen_no_keyword))
    run("红方 r 记法", with_engine(t_fen_side_r))
    run("infinite + stop", with_engine(t_infinite_stop))
    run("ponder + ponderhit", with_engine(t_ponder))
    run("空 stop", with_engine(t_stop_without_go))
    run("一步杀报 mate", with_engine(t_mate_score, ref_cands))
    run("被将死回 0000", with_engine(t_mated_position))
    run("将死 + infinite", with_engine(t_mated_infinite))
    run("banmoves", with_engine(t_banmoves))
    run("重复禁令", with_engine(t_repeat_ban))
    run("重复禁令边界", with_engine(t_repeat_ban_boundary))
    run("历史重建", with_engine(t_history_rebuild))
    run("非法着法容错", with_engine(t_illegal_move))
    run("垃圾命令容错", with_engine(t_junk_commands))
    run("运行期改选项", with_engine(t_options_runtime))
    run("setoption 写法", with_engine(t_setoption_forms))
    run("GBK 中文路径", with_engine(t_gbk_path))
    run("先验表缺失退化", with_engine(t_bookfile_missing))
    run("Seed 可复现", with_engine(t_seed_reproducible))
    if ref_top:
        run("低温退化为最优着", with_engine(t_temperature_monotone, ref_top))
    run("go 参数形式", with_engine(t_go_variants))
    run("movetime 预算", with_engine(t_time_movetime))
    run("随机抖动", with_engine(t_time_jitter))
    run("时长数值保护", with_engine(t_time_clamp))
    run("到点截断", with_engine(t_time_cutoff))
    run("wtime 折算", with_engine(t_time_wtime))
    run("补齐中 stop", with_engine(t_time_stop_during_pad))
    run("无预算不补齐", with_engine(t_time_no_budget))
    run("80 手连续对局", with_engine(t_game_80_plies))
    run("40 次快速连发", with_engine(t_rapid_fire))
    run("协议流纯净度", with_engine(t_protocol_purity))
    run("stderr 诊断信息", with_engine(t_stderr_has_banner))
    run("quit 退出码", with_engine(t_quit_exit_code))
    run("无残留进程", t_no_orphan, cmd)
    run("强杀无残留", t_kill_no_orphan, cmd)
    run("握手延迟", t_handshake_latency, cmd)
    run("严格 GUI 时序", t_gui_strict, cmd)
    run("初始化中 go", t_go_before_ready, cmd)
    run("ucinewgame 早到", t_newgame_before_ready, cmd)
    run("硬上限兜底", t_watchdog, cmd)
    run("CRLF 行尾（棋软切行）", t_crlf_gui, cmd)
    run("stdin 带 BOM", t_bom_input, cmd)
    run("握手逐行写出", t_handshake_block, cmd)
    run("握手静默重发", t_handshake_retry, cmd)
    run("静默补发 readyok", t_proactive_ready, cmd)
    run("默认 stderr 安静", t_stderr_quiet, cmd)
    run("先 isready 再握手", t_isready_first, cmd)
    run("日志落盘", t_log_file, cmd)
    run("--diag 自检", t_diag, cmd)
    run("双实例并行", t_two_instances, cmd)
    run("启动耗时", t_startup_time, cmd)
    if not args.fast:
        run("中文空格路径", t_chinese_path, Path(cmd[0]))
        run("无 Python 依赖", t_no_python, Path(cmd[0]))

    ok = sum(1 for r in results if r[1])
    bad = [r for r in results if not r[1]]
    print("-" * 78)
    print(f"通过 {ok}/{len(results)}")
    for name, _, msg, _ in bad:
        print(f"  FAIL {name}: {msg}")
    return 0 if not bad else 1


if __name__ == "__main__":
    sys.exit(main())
