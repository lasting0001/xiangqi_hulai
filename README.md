# 三层拟人象棋引擎（棋谱先验 / 引擎打分 / 温度采样）

Duffish 3 走 UCI 子进程，采样器本体是 C#，用 Windows 自带的 .NET Framework 编译器
一次编成单文件 exe——不需要 Python、不需要 .NET SDK、不需要 VC++ 运行库。

> **引擎二进制不入库。** 仓库不含 `Duffish3_bmi2.exe` 与 `xiangqi-agg20260512.nnue`
> （第三方再分发风险，GPL-3.0）。请自备引擎放到 `引擎/Duffish3/` 下，或用环境变量
> `XIANGQI_ENGINE_DIR` / `XIANGQI_ENGINE_EXE` 指定。缺失时采样器退化成"合法随机着"，
> 不会崩。

---

## 1. 结果

语料：World Xiangqi Federation 赛事棋谱 37,477 局（去重后），留出 30,096 个局面
（三桶各 10,032）。引擎：`Duffish3_bmi2.exe`，depth 6 / MultiPV 8。

| 桶 | 样本 | **采样匹配** | argmax top-1 | top-3 | 引擎基线 | 先验基线 | 先验覆盖 | 候选上限 | T | w_e |
|---|---|---|---|---|---|---|---|---|---|---|
| t1 全国个人赛 | 6,612 | **39.5%** | 59.3% | 84.2% | 46.8% | 78.4% | 39.1% | 94.4% | 0.698 | 0.500 |
| t2 联赛/团体 | 6,688 | **36.8%** | 57.7% | 82.7% | 46.2% | 77.1% | 36.2% | 93.6% | 0.810 | 0.500 |
| t3 杯赛/国际/快棋 | 6,688 | **37.4%** | 57.2% | 81.8% | 45.2% | 77.1% | 34.6% | 93.4% | 0.810 | 0.440 |

```
采样匹配 ∈ [33%,43%] : PASS
top-3 >= 60%          : PASS
参数单调 (T↑ / w_e↓)  : PASS
```

> 这组数字来自 v1.5 的拟合与验收流程（`python-runtime` 分支可复现）。v2.0 是同一套
> 公式与参数的 C# 移植，用**黄金数据自检 143/143** 与**协议套件 54/54** 验证行为一致，
> 未重跑语料级验收。

## 2. 指标怎么定的（重要）

**argmax 命中率对温度完全不变**——softmax 除以 T 不改变排序。所以"top-1 匹配率"在三层
温度采样下，只有定义成 **E[p(人类着法)]**（"让模型走一步、与人类一致的概率"）才有意义，
否则温度层就是个装饰。

因此两个指标都报：

- **采样匹配** = E[p(人类着法)]，温度可调，用于标定窗口 → 这是主指标
- **argmax top-1 / top-3** = 概率最大的那步是否命中，纯排序指标，T 不参与

## 3. 目录

```
cs/                  C# 实现（9 个文件，约 3,700 行，只用 BCL）
  Board.cs           棋盘：FEN / UCI 走法 / 合法着生成 / Zobrist（含 MT19937 移植）
  Engine.cs          Duffish3 封装：常驻进程 + 读线程 + 超时重拉 + MultiPV 解析
  Book.cs            先验表：排序键 + 偏移 + 平行数组，二分查找
  Params.cs          分桶参数（内置默认值，可被 data/params.json 覆盖）
  Sampler.cs         协议状态机 / 时间控制 / 重复禁令 / 历史续接
  Stdio.cs           stdin 编码嗅探 + stdout 严格协议流
  Win.cs             路径解析 + Job Object + 内置资源解包
  Util.cs            单调时钟 + 运行日志
  Program.cs         入口 / --version / --diag / --selftest

build_cs.bat         一键编译（找系统自带编译器，输出 dist_cs/hulai.exe）
tools/
  test_engine.py     协议全面测试（60 项，驱动 exe 走 stdin/stdout）
  convert_book.py    book.pkl -> book.bin(gzip) + 黄金自检数据
  lint_cs5.py        C# 5 语法守卫（自带编译器不支持 C# 6+）
  pack_cs.py         打发布包（exe + engine/ + 使用说明）
  verify_cs.bat      构建 + 黄金自检 + 协议套件，一条命令

xq/board.py          棋盘参考实现：测试用它独立校验着法合法性，convert_book 用它算哈希
data/
  book.pkl           先验表原始数据（Python pickle，61,860 局面）
  book.bin           先验表二进制（gzip，763 KB，编译时内嵌进 exe）
  selftest.txt       黄金自检数据（53 个局面的期望哈希 / 合法着 / 先验表计数）
  params.json        分桶参数（t1/t2/t3 的 T / w_b / tau）
  meta.json          语料与切分统计
  heldout.jsonl      30,096 个留出局面（benchmark 数据）
引擎/Duffish3/        第三方引擎与 NNUE（不入库，自行放置）
dist_cs/              构建产物（不入库）
```

## 4. 给 GUI 用

发布包解压后是"exe + engine 目录"，**保持相对位置**：

```
hulai.exe                            0.9 MB   主程序（内置先验表）
engine/Duffish3_bmi2.exe             1.5 MB   取分引擎
engine/xiangqi-agg20260512.nnue     10.7 MB   引擎权重
```

GUI 里加载 `hulai.exe`：兵河五四 / Arena 选 UCI，象棋巫师 / 弈天选 UCCI
（双协议自动识别，`uci`→`uciok`，`ucci`→`ucciok`）。详见 **`UCI使用说明.md`**。

时间控制：GUI 给的 `movetime` / `wtime btime` 会被真正执行——预算太小自动降深度防超时
（A 兜底），出分后再补一段停顿让节奏像人（B 补齐）：目标时长 = 棋软预算 +
`[ThinkRandomMin, ThinkRandMax]` 的随机抖动，再减去预算的 8%（夹在 20–200 ms）留余量，最终夹进 `[100, 30000]` ms。

另外三条"不许没回应"的硬约束（v2.0.2）：

- **协议流行尾一律 `\r\n`**：国产棋软里不少是 Delphi/VC 手写管道读取，按 `#13#10` 切行；
  只写 `\n` 会被判成"一行都没结束"，`ucciok` / `readyok` / `bestmove` 全部收不到
  —— 这就是「引擎未在预期时间内响应」最直接的那个原因。
- **协议循环永不被阻塞**：`ucinewgame` 不再等初始化（早到就记账、起来后补发），
  `isready` 最多为初始化等 0.9 s，`position`/`stop` 对在途搜索只做限时 join。
- **每条 `go` 必有 `bestmove`**：单步硬上限 = 目标时长 + 1.2 s，到点看门狗直接回一条
  合法着（优先用引擎已搜到的最优着）。日志里会留 `watchdog: gen=N 超过硬上限`。

加载慢、GUI 报「引擎未在预期时间内响应」时：每次运行都会写 `hulai.log`
（exe 同级，写不进去就落 `%TEMP%`），里面 `>>` 是 GUI 的命令、`<<` 是引擎的回复、
`慢命令` 是堵住协议循环的那条、每行带毫秒时间戳；`hulai.exe --diag` 会打印各阶段耗时。

## 5. 构建与验证

```bash
python tools/convert_book.py     # book.pkl -> data/book.bin + data/selftest.txt
build_cs.bat                     # 一次编译 -> dist_cs/hulai.exe
tools\verify_cs.bat              # 构建 + 自检 + 60 项协议测试，一条命令
```

`build_cs.bat` 自己找 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`
（找不到退 32 位 Framework），显式 `/codepage:65001`，把先验表与自检数据用 `/resource:`
嵌进去。**注意**：自带编译器只支持 C# 5，不能写 `$"..."`、`?.`、`nameof`、表达式体成员、
元组、`out var`；`tools/lint_cs5.py` 会在提交前拦下这类语法。

三条验收线：

| 命令 | 验什么 |
|---|---|
| `hulai.exe --selftest` | Zobrist（MT19937 逐位复刻 CPython `random`）、53 个局面的哈希与合法着、34 个局面的先验表计数。不需要引擎 |
| `python tools/test_engine.py --exe dist_cs\hulai.exe` | 60 项协议测试：握手、合法性、infinite/stop、ponder、将死回 0000、重复禁令、历史续接、时间控制、严格 GUI 时序、初始化中 go、无残留进程、协议纯净度 |
| `hulai.exe --diag` | 各阶段启动耗时，用来判断 GUI 加载超时卡在哪 |

当前状态：自检 **143/143**、协议套件 **60/60**（936 与 65001 两种控制台代码页各跑一遍）。

## 6. 模型

```
logit_i = ( w_b · log p_book(m_i) − (w_e / τ) · Δcp_i ) / T
p       = softmax(logit)
```

- `p_book(m) = (C(s,m) + α) / (ΣC + α·K)`，α=1；先验表只统计 ply ≤ 32、ΣC ≥ 2 的局面
- `Δcp = clamp(cp_best − cp_i, 0, 1500)`，`Δ > 300cp` 的候选整体剔除（"不会下大漏着"的保险丝）
- 候选 support = 引擎 MultiPV 8 的合法着，保证每一步都过质量下限
- 每桶参数 `(T, w_b, τ)`，约束 `T(t1) ≤ T(t2) ≤ T(t3)`、`w_e(t1) ≥ w_e(t2) ≥ w_e(t3)`

## 7. 关键设计决策

**打分与采样解耦。** 3 万局面的引擎打分只跑一次落盘，之后所有调参都是纯数值计算。
要是耦合，调一次参 4 分钟，`[33,43]` 这种窗口根本调不动。

**绝不为每次调用起进程。** 实测 UCI 往返 0.08 ms，但 Windows 下每次 CreateProcess +
10.7 MB NNUE 加载要 300–600 ms。全程常驻进程。

**不用 `UCI_LimitStrength` / `Skill Level` 降智。** 那产出的是确定性弱引擎，不是人类分布。
拟人化只发生在采样层。

**标定用全局标量 g 乘到 T 上，二分 40 次。** 因为 g 同时作用于三桶，单调性自动保持。

**棋规规避放在采样层，不指望引擎。** Duffish3 没有棋规选项（对比皮卡鱼的
`Repetition Rule`），实测在必败局面下会把长将循环评成 **+124 分**、同期次选是
`mate -6`——它会**主动求长将**。所以采样层加了一道 `RepeatBan`（默认 3，禁止走成同一
局面第 N 次出现）：长将、长捉在实战中都必然形成局面循环，挡重复就同时挡住了两者。
首选被禁时用 UCI 的 `searchmoves` 在合法集合里重搜，让引擎真的重新规划，而不是"取第二名"。

**C# 版为什么用扁平数组存先验表。** Python 的 dict-of-Counter 常驻 40–60 MB；换成
"排序键 + 偏移 + 平行数组"后 61,860 个局面只占 1.1 MB，查询是 `Array.BinarySearch`。

## 8. 已知限制（必须知道）

1. **绝对数字与"业4"不可比。** 语料全部是全国个人赛/象甲/队际赛，棋手是大师级。
   `[33,43]` 这个窗口是重新标定的。
2. **三桶强度差距很小，单调性是弱证据。** 原始 MLE 的 `w_b` 是 0.50 / 0.50 / 0.56，
   差异仅 6pp；`T` 在 t2 与 t3 上并列 0.810。"参数单调"成立，但只有 t1 vs t3 是真差异。
3. **先验只覆盖 38.8% 的留出局面**，按 ply 自然衰减：ply 3 为 99.9%，ply 16 为 50.9%，
   ply 33 之后归零。ply > 32 的位置全靠引擎层。
4. **60 回合自然限着未实现**，只有"重复局面 3 次判和 + 300 手触顶"。
5. **`RepeatBan` 只挡重复，不做定性裁决**：不区分长将/长捉/长兑，也不识别"分捉多子"
   这类不形成循环的违规。想要贴天天象棋口径就调到 5。
6. **重复计数依赖历史**：GUI 只发 `position fen <当前局面>` 时，靠"我方上一步 + 反推
   对方一步"续 hash 链；换对手、导入棋谱或对方连走两步以上会触发重置。
7. **候选 support 限定在引擎 top-8**，人类着法落在其外的占 6.3%，这部分 top-1/top-3
   必然失手（候选上限 93–94%）。
8. **`Level` 的棋力区分度很小**，真正能调的是 `Temperature`。

## 9. 版本与分支

| 版本 | 内容 |
|---|---|
| **v2.0.6** | 时序收尾：补齐提前量从固定 15 ms 改成**预算的 8%（20–200 ms）**——实测揭棋界面每步 1000 ms 预算下被它的计时器卡到「搜索到达时限」3 次；改后 GUI 侧约 954 ms 回，留出 46 ms 余量；stdin 空闲心跳改为 5 s 后每分钟一条 |
| v2.0.5 | 治「GUI 说发了、我们收不到」的根：stdin 改成**自己 DuplicateHandle 复制一份**来读（.NET 的 Console 流是 ownsHandle=true，`Process.StandardInput` 又会在同一句柄上再建一个拥有型流，任一次终结都可能关掉管道 → GUI 写入报 ERROR_NO_DATA、写通道直接死掉）；握手改回**逐行写**（一次 792 字节会被小读缓冲切断、留下半行残留）；stdin 改 PeekNamedPipe 轮询并 5s 打心跳 |
| v2.0.4 | 治「GUI 收到 uciok 但 isready 送不进来」：拉 Duffish3 推迟到握手回复后 120 ms（避开 GUI 发首条命令的窗口）；静默 400 ms 主动补发 readyok；清掉协议管道的 HANDLE_FLAG_INHERIT，子进程不再继承；逐块记录 stdin 原始字节 |
| v2.0.3 | 诊断版：日志记录标准句柄类型（pipe/char）、父进程名、每次读到的原始字节；握手整块一次写出；stderr 默认静默（防 GUI 合并通道）；握手静默 2 s 自动换行尾重发；stdout 不是管道时自动改走 stderr |
| v2.0.2 | 治「引擎未在预期时间内响应」的**真正原因**：协议流行尾改为 `\r\n`（Python 版是文本模式自动转 CRLF，C# 版裸流只写 `\n`，按 `#13#10` 切行的棋软一行都收不到）；stdin 剥 BOM/NUL，首行原始字节记 hex |
| v2.0.1 | 治「引擎未在预期时间内响应」：握手路径零磁盘 I/O、`ucinewgame` 不再阻塞协议循环、`isready` 等待 0.9 s、单步硬上限 + 看门狗兜底 `bestmove`、补齐留余量、引擎超时 60 s→15 s |
| v2.0 | C# 单文件版（自带编译器直编，零 Python 依赖），行为对齐 Python v1.5 |

| 分支 | 内容 |
|---|---|
| `main` | C# 实现（v2.0.6）+ 构建/验证工具 + 先验表数据 |
| `hunan_backup` | 改名前的完整快照（项目名 `xiangqi_hunan`、引擎名 `HunanSampler`），留档用 |
| `python-runtime` | v1.5 的完整 Python 实现：运行时、离线拟合流程（`dataset/score/fit/policy/eval/selfplay`）、语料与实验数据 |

Python 运行时已从 main 移除（`xq/` 只留 `board.py` 作为测试用的参考实现）。
需要重跑拟合、重新生成 `book.pkl` 或复现 §1 的验收指标时，切到 `python-runtime` 分支。

### 改名记录

项目与引擎在 2026-12 统一改名，旧名不再使用：

| 旧 | 新 |
|---|---|
| 仓库 / 项目名 `xiangqi_hunan` | `xiangqi_hulai` |
| 引擎 exe `HunanSampler.exe` | `hulai.exe` |
| UCI/UCCI `id name` `Hunan Sampler` | `hulai` |
| 日志 `HunanSampler.log` | `hulai.log` |
| 环境变量 `HUNAN_LOG` / `HUNAN_VERBOSE` / `HUNAN_EOL` / `HUNAN_TEST_HARD_MS` | `HULAI_LOG` / `HULAI_VERBOSE` / `HULAI_EOL` / `HULAI_TEST_HARD_MS` |
| C# 命名空间 `Hunan` | `Hulai` |

旧仓库地址会由 GitHub 重定向到新地址；改名前的完整版本在 `hunan_backup` 分支。
**行为与参数没有任何变化**（仍是 v2.0.6），只换名字——自检 143/143、协议套件 60/60 照旧全过。

## 10. 许可

本项目（采样器源码、构建流程、文档）采用 **GNU General Public License v3.0**，全文见 `LICENSE`。

```
Copyright (C) 2026 lasting0001

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
```

选择 GPL-3.0 的原因：本引擎的核心依赖 `Duffish3`（[lxsgx23/Duffish](https://github.com/lxsgx23/Duffish)）
本身是 GPL-3.0。发布包内嵌了它的二进制与 NNUE 权重，按 GPL-3.0 分发组合作品时，
整体必须以同一许可证发布，并提供对应源码：

- 本仓库源码：<https://github.com/lasting0001/xiangqi_hulai>
- Duffish3 源码：<https://github.com/lxsgx23/Duffish>

仓库本身**不含**任何第三方二进制（见 `.gitignore`），只有 Release 附件里才有打包好的 zip。
