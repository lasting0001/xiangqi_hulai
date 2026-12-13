#!/usr/bin/env python
"""把 C# 版打成发布包（A 方案：小 exe + engine/ 目录）。

产物：
    dist_cs/hulai-v{版本}-exe.zip
        hulai.exe
        engine/Duffish3_bmi2.exe
        engine/xiangqi-agg20260512.nnue
        使用说明.txt        (UTF-8 with BOM，记事本直接打开不乱码)

说明书正文在 docs/使用说明.txt（纯文本，独立维护），这里只负责：
读它 -> 把首行版本号对齐到 cs/Sampler.cs -> 加 BOM 塞进 zip。
改文案不用动这个脚本，改那一个 txt 就够了。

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
MANUAL = ROOT / "docs" / "使用说明.txt"

VERSION_IN_MANUAL = re.compile(r"(?m)^hulai (\d+\.\d+(?:\.\d+)?)")


def version():
    """从 cs/Sampler.cs 读版本号（唯一权威来源）。"""
    text = (ROOT / "cs" / "Sampler.cs").read_text(encoding="utf-8")
    m = re.search(r'public const string Version = "([^"]+)"', text)
    if not m:
        raise SystemExit("无法从 cs/Sampler.cs 读出 Version")
    return m.group(1)


def manual_text(ver):
    """读说明书，并把首行版本号对齐到 ver（源文件落后时给出提示）。"""
    text = MANUAL.read_text(encoding="utf-8-sig")
    m = VERSION_IN_MANUAL.search(text)
    if not m:
        raise SystemExit("docs/使用说明.txt 首行应形如：hulai 1.2.3（胡来）— ...")
    if m.group(1) != ver:
        print("提示：说明书版本 %s -> %s（打包时已自动对齐，"
              "记得把 docs/使用说明.txt 首行也改掉）" % (m.group(1), ver))
        text = text[:m.start(1)] + ver + text[m.end(1):]
    return text


def main():
    for p in (EXE, ENGINE_EXE, NNUE, MANUAL):
        if not p.exists():
            raise SystemExit("缺少 %s" % p)

    ver = version()
    txt = manual_text(ver)
    out = ROOT / "dist_cs" / ("hulai-v%s-exe.zip" % ver)
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        z.write(EXE, "hulai.exe")
        z.write(ENGINE_EXE, "engine/Duffish3_bmi2.exe")
        z.write(NNUE, "engine/xiangqi-agg20260512.nnue")
        # UTF-8 with BOM：记事本在 Win7 / 老版本上也能认出编码
        z.writestr("使用说明.txt", ("\ufeff" + txt).encode("utf-8"))

    size = out.stat().st_size / 1024 / 1024
    print("打包完成 %s  (%.1f MB)" % (out, size))
    with zipfile.ZipFile(out) as z:
        for info in z.infolist():
            print("  %-40s %10d" % (info.filename, info.file_size))
    return 0


if __name__ == "__main__":
    sys.exit(main())
