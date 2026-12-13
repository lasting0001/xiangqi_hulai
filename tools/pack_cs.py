#!/usr/bin/env python
"""把 C# 单文件版打成发布包。

产物：
    dist_cs/hulai-v{版本}-single-exe.zip
        hulai.exe           主程序（先验表 + Pikafish 引擎都内嵌）
        使用说明.txt        (UTF-8 with BOM，记事本直接打开不乱码)

v2.1.0 起发布包只有一个 exe：打分引擎用 Pikafish 传统版，它的 NNUE 权重在
自己的 exe 里，所以「引擎 + 权重 + 先验表」全都能塞进 hulai.exe，解压即用，
不需要 engine/ 目录，也不需要 .nnue 文件。

说明书正文在 docs/使用说明.txt（纯文本，独立维护），这里只负责：
读它 -> 把首行版本号对齐到 cs/Sampler.cs -> 加 BOM 塞进 zip。

引擎二进制不入库（.gitignore），所以这个脚本只在能拿到它的机器上跑得通。

用法：
    python tools/pack_cs.py            # 用 cs/Sampler.cs 里的 Version
"""
import re
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
EXE = ROOT / "dist_cs" / "hulai.exe"
MANUAL = ROOT / "docs" / "使用说明.txt"

VERSION_IN_MANUAL = re.compile(r"(?m)^hulai (\d+\.\d+(?:\.\d+)?)")
# 单文件版下限：0.9 MB 主程序 + 1.2 MB 引擎。小于它就说明编成了 multi 布局。
SINGLE_MIN_BYTES = 1700 * 1024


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
    for p in (EXE, MANUAL):
        if not p.exists():
            raise SystemExit("缺少 %s" % p)

    size = EXE.stat().st_size
    if size < SINGLE_MIN_BYTES:
        raise SystemExit("hulai.exe 只有 %d 字节，不像单文件版（引擎没内嵌）。"
                         "先跑 build_cs.bat（默认 single 布局）。" % size)

    ver = version()
    txt = manual_text(ver)
    out = ROOT / "dist_cs" / ("hulai-v%s-single-exe.zip" % ver)
    # UTF-8 with BOM：记事本在 Win7 / 老版本上也能认出编码；
    # 行尾统一成 CRLF：Win7 的记事本不认裸 LF，会把整份说明显示成一行。
    body = ("\ufeff" + txt).replace("\r\n", "\n").replace("\n", "\r\n")
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        z.write(EXE, "hulai.exe")
        z.writestr("使用说明.txt", body.encode("utf-8"))

    mb = out.stat().st_size / 1024 / 1024
    print("打包完成 %s  (%.2f MB)" % (out, mb))
    with zipfile.ZipFile(out) as z:
        for info in z.infolist():
            print("  %-40s %10d" % (info.filename, info.file_size))
    return 0


if __name__ == "__main__":
    sys.exit(main())
