#!/usr/bin/env python
"""把 C# 版打成发布包（A 方案：小 exe + engine/ 目录）。

产物：
    dist_cs/hulai-v2.0-exe.zip
        hulai.exe
        engine/Duffish3_bmi2.exe
        engine/xiangqi-agg20260512.nnue
        使用说明.txt

引擎二进制与 NNUE 不入库（.gitignore），只从本机 引擎/Duffish3/ 取，
所以这个脚本只在能拿到引擎的机器上跑得通。

用法：
    python tools/pack_cs.py            # 用 cs/Sampler.cs 里的 Version
"""
import re
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
EXE = ROOT / "dist_cs" / "hulai.exe"
ENGINE_DIR = ROOT / "引擎" / "Duffish3"
ENGINE_EXE = ENGINE_DIR / "Duffish3_bmi2.exe"
NNUE = ENGINE_DIR / "xiangqi-agg20260512.nnue"

README = """hulai {ver} — 拟人象棋引擎（C# 单文件版）
=====================================================

这是一个"拟人采样器"，不是强力引擎。它内部调用 Duffish 3 取分，
再按"棋谱先验 + 引擎打分 + 温度"三层分布采样一步棋。默认 Temperature 100
下棋力明显低于 Duffish 3 本体，这是设计目标。

目录结构（两个文件都必须在，且保持相对位置）：

    hulai.exe                 主程序（约 0.9 MB，内置先验表）
    engine/Duffish3_bmi2.exe  取分引擎（第三方，GPL-3.0）
    engine/xiangqi-agg20260512.nnue
                              引擎权重（10.7 MB）

运行要求
--------
* Windows，.NET Framework 4.5+（Win10 / Win11 自带 4.8，无需安装任何东西）
* 不需要 Python，不需要 .NET SDK，不需要 VC++ 运行库

在象棋 GUI 里加载
-----------------
兵河五四 / Arena：引擎文件选 hulai.exe，协议选 UCI
象棋巫师（XQWizard）：协议选 UCCI
弈天 / 其他 UCCI 平台：按 UCCI 引擎注册，指向 hulai.exe

双协议自动识别：收到 uci 回 uciok，收到 ucci 回 ucciok。

自检
----
    hulai.exe --version     版本号
    hulai.exe --diag        各阶段启动耗时（判断加载是否超时）
    hulai.exe --selftest    黄金数据自检（Zobrist / 合法着 / 先验表）

排障
----
每次运行都会写 hulai.log（exe 同级，写不进去落 %TEMP%）。
里面 >> 是 GUI 的命令、<< 是引擎的回复，每行带毫秒时间戳。

加载/走子时序（v2.0.2）：协议流行尾固定 CRLF（按 #13#10 切行的棋软才认得出）；
从进程启动到 ucciok 不碰磁盘；isready 最多等初始化 0.9 秒；
每条 go 都有 bestmove 兜底（单步硬上限 = 目标时长 + 1.2 秒，到点回一条合法着，
日志里留 watchdog 记录），不会让 GUI 报「引擎未在预期时间内响应」。

想换引擎或先验表又不想重新编译时，把 engine/ 换成你自己的一套即可，
查找顺序是：环境变量 → exe 同级 → 逐级向上两级。

许可
----
本程序采用 GNU General Public License v3.0。
内置引擎 Duffish3（https://github.com/lxsgx23/Duffish）同为 GPL-3.0。
源码：https://github.com/lasting0001/xiangqi_hulai
"""


def version():
    text = (ROOT / "cs" / "Sampler.cs").read_text(encoding="utf-8")
    m = re.search(r'public const string Version = "([^"]+)"', text)
    if not m:
        raise SystemExit("无法从 cs/Sampler.cs 读出 Version")
    return m.group(1)


def main():
    for p in (EXE, ENGINE_EXE, NNUE):
        if not p.exists():
            raise SystemExit("缺少 %s" % p)

    ver = version()
    out = ROOT / "dist_cs" / ("hulai-v%s-exe.zip" % ver)
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        z.write(EXE, "hulai.exe")
        z.write(ENGINE_EXE, "engine/Duffish3_bmi2.exe")
        z.write(NNUE, "engine/xiangqi-agg20260512.nnue")
        z.writestr("使用说明.txt", README.format(ver=ver))

    size = out.stat().st_size / 1024 / 1024
    print("打包完成 %s  (%.1f MB)" % (out, size))
    with zipfile.ZipFile(out) as z:
        for info in z.infolist():
            print("  %-40s %10d" % (info.filename, info.file_size))
    return 0


if __name__ == "__main__":
    sys.exit(main())
