// 象棋棋盘：FEN / UCI 走法 / 合法性判定 / Zobrist。
//
// 这是 xq/board.py 的逐行移植，坐标系与 UCCI 一致：
//     file 0..8  -> a..i（红方视角从左到右）
//     rank 0..9  -> 红方底线为 0，黑方底线为 9
//     index = rank * 9 + file
// FEN 行序从 rank 9 到 rank 0。
//
// 两个地方必须与 Python 完全一致，否则先验表查不中：
//   1. Zobrist 表来自 Python random.Random(0x5EED).getrandbits(64)，
//      这里用 Mt19937 精确复刻（init_by_array + 两字拼 64 位）。
//   2. 哈希只含"局面 + 走子方"，不含步数/回合。
//
// 编译约束：本文件必须能被 .NET Framework 4.x 自带的 csc.exe（C# 5）编译，
// 因此不使用字符串插值、?.、nameof、表达式体成员、元组等 C# 6+ 语法。

using System;
using System.Collections.Generic;
using System.Text;

namespace Hulai
{
    /// <summary>MT19937，与 CPython random 模块的 getrandbits(64) 位级一致。</summary>
    internal sealed class Mt19937
    {
        private const int N = 624;
        private const int M = 397;
        private readonly uint[] mt = new uint[N];
        private int mti = N + 1;

        public Mt19937(uint seed)
        {
            uint[] key = new uint[] { seed };
            InitByArray(key);
        }

        private void InitGenrand(uint s)
        {
            unchecked
            {
                mt[0] = s;
                for (int i = 1; i < N; i++)
                {
                    mt[i] = 1812433253u * (mt[i - 1] ^ (mt[i - 1] >> 30)) + (uint)i;
                }
                mti = N;
            }
        }

        private void InitByArray(uint[] key)
        {
            unchecked
            {
                InitGenrand(19650218u);
                int i = 1;
                int j = 0;
                int k = N > key.Length ? N : key.Length;
                for (; k > 0; k--)
                {
                    mt[i] = (mt[i] ^ ((mt[i - 1] ^ (mt[i - 1] >> 30)) * 1664525u))
                            + key[j] + (uint)j;
                    i++;
                    j++;
                    if (i >= N) { mt[0] = mt[N - 1]; i = 1; }
                    if (j >= key.Length) j = 0;
                }
                for (k = N - 1; k > 0; k--)
                {
                    mt[i] = (mt[i] ^ ((mt[i - 1] ^ (mt[i - 1] >> 30)) * 1566083941u)) - (uint)i;
                    i++;
                    if (i >= N) { mt[0] = mt[N - 1]; i = 1; }
                }
                mt[0] = 0x80000000u;
            }
        }

        public uint NextUInt32()
        {
            unchecked
            {
                uint y;
                uint mag01 = 0u;
                if (mti >= N)
                {
                    int kk;
                    for (kk = 0; kk < N - M; kk++)
                    {
                        y = (mt[kk] & 0x80000000u) | (mt[kk + 1] & 0x7fffffffu);
                        mag01 = (y & 1u) != 0u ? 0x9908b0dfu : 0u;
                        mt[kk] = mt[kk + M] ^ (y >> 1) ^ mag01;
                    }
                    for (; kk < N - 1; kk++)
                    {
                        y = (mt[kk] & 0x80000000u) | (mt[kk + 1] & 0x7fffffffu);
                        mag01 = (y & 1u) != 0u ? 0x9908b0dfu : 0u;
                        mt[kk] = mt[kk + (M - N)] ^ (y >> 1) ^ mag01;
                    }
                    y = (mt[N - 1] & 0x80000000u) | (mt[0] & 0x7fffffffu);
                    mag01 = (y & 1u) != 0u ? 0x9908b0dfu : 0u;
                    mt[N - 1] = mt[M - 1] ^ (y >> 1) ^ mag01;
                    mti = 0;
                }
                y = mt[mti++];
                y ^= (y >> 11);
                y ^= (y << 7) & 0x9d2c5680u;
                y ^= (y << 15) & 0xefc60000u;
                y ^= (y >> 18);
                return y;
            }
        }

        /// <summary>与 CPython getrandbits(64) 一致：先出的字在低位。</summary>
        public ulong NextUInt64()
        {
            ulong lo = NextUInt32();
            ulong hi = NextUInt32();
            return lo | (hi << 32);
        }
    }

    internal static class Zobrist
    {
        /// <summary>表内棋子顺序，必须与 board.py 的 "KABNRCPkabnrcp" 一致。</summary>
        public const string PieceOrder = "KABNRCPkabnrcp";
        public const int Squares = 90;

        public static readonly ulong[] Table;
        public static readonly ulong Side;

        static Zobrist()
        {
            Mt19937 rng = new Mt19937(0x5EED);
            Table = new ulong[PieceOrder.Length * Squares];
            // 调用顺序必须与 Python 的 dict 推导式一致：棋子外层、格子内层
            for (int p = 0; p < PieceOrder.Length; p++)
            {
                for (int i = 0; i < Squares; i++)
                {
                    Table[p * Squares + i] = rng.NextUInt64();
                }
            }
            Side = rng.NextUInt64();
        }

        public static int PieceIndex(char piece)
        {
            return PieceOrder.IndexOf(piece);
        }
    }

    internal sealed class Board
    {
        public const string Files = "abcdefghi";
        public const char Red = 'r';
        public const char Black = 'b';

        public const string StartFen =
            "rnbakabnr/9/1c5c1/p1p1p1p1p/9/9/P1P1P1P1P/1C5C1/9/RNBAKABNR w - - 0 1";

        private static readonly int[] PalaceFiles = new int[] { 3, 4, 5 };
        private static readonly int[] OrthoF = new int[] { 0, 0, 1, -1 };
        private static readonly int[] OrthoR = new int[] { 1, -1, 0, 0 };
        private static readonly int[] KnightF = new int[] { 1, -1, 1, -1, 2, 2, -2, -2 };
        private static readonly int[] KnightR = new int[] { 2, 2, -2, -2, 1, -1, 1, -1 };
        private static readonly int[] DiagF = new int[] { 1, 1, -1, -1 };
        private static readonly int[] DiagR = new int[] { 1, -1, 1, -1 };
        private static readonly int[] ElephF = new int[] { 2, 2, -2, -2 };
        private static readonly int[] ElephR = new int[] { 2, -2, 2, -2 };

        public char[] Sq;
        public char Side;
        public ulong Hash;
        public List<ulong> History;

        private Board(char[] sq, char side, bool computeHash)
        {
            Sq = sq;
            Side = side;
            if (computeHash)
            {
                Hash = ComputeHash();
                History = new List<ulong>();
                History.Add(Hash);
            }
        }

        public Board(char[] sq, char side) : this(sq, side, true)
        {
        }

        // ---------- 构造 ----------
        public static Board Start()
        {
            return FromFen(StartFen);
        }

        public static Board FromFen(string fen)
        {
            if (fen == null) throw new FormatException("empty FEN");
            string[] toks = fen.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (toks.Length == 0) throw new FormatException("empty FEN");
            string[] rows = toks[0].Split('/');
            if (rows.Length != 10) throw new FormatException("bad FEN rows: " + fen);

            char[] sq = new char[90];
            for (int ri = 0; ri < 10; ri++)
            {
                int r = 9 - ri;
                int f = 0;
                string row = rows[ri];
                for (int ci = 0; ci < row.Length; ci++)
                {
                    char ch = row[ci];
                    if (ch >= '0' && ch <= '9')
                    {
                        f += ch - '0';
                    }
                    else
                    {
                        if (f > 8) throw new FormatException("bad FEN row width: " + row);
                        sq[r * 9 + f] = ch;
                        f++;
                    }
                }
                if (f != 9) throw new FormatException("bad FEN row width: " + row);
            }

            char side = Red;
            if (toks.Length > 1)
            {
                string s = toks[1].ToLowerInvariant();
                // UCI/多数 GUI 用 "w"；部分 UCCI 软件用 "r"/"red" 表示红方
                side = (s == "b" || s == "black") ? Black : Red;
            }
            return new Board(sq, side);
        }

        public string ToFen()
        {
            return ToFen(1, 0);
        }

        public string ToFen(int ply, int halfmove)
        {
            StringBuilder sb = new StringBuilder(96);
            for (int ri = 0; ri < 10; ri++)
            {
                int r = 9 - ri;
                int empty = 0;
                if (ri > 0) sb.Append('/');
                for (int f = 0; f < 9; f++)
                {
                    char p = Sq[r * 9 + f];
                    if (p == '\0')
                    {
                        empty++;
                    }
                    else
                    {
                        if (empty > 0)
                        {
                            sb.Append((char)('0' + empty));
                            empty = 0;
                        }
                        sb.Append(p);
                    }
                }
                if (empty > 0) sb.Append((char)('0' + empty));
            }
            sb.Append(Side == Red ? " w - - " : " b - - ");
            sb.Append(halfmove);
            sb.Append(' ');
            sb.Append(ply);
            return sb.ToString();
        }

        public Board Copy()
        {
            char[] s = new char[90];
            Array.Copy(Sq, s, 90);
            Board b = new Board(s, Side, false);
            b.Hash = Hash;
            b.History = new List<ulong>(History);
            return b;
        }

        // ---------- 哈希 ----------
        private ulong ComputeHash()
        {
            ulong h = 0;
            for (int i = 0; i < 90; i++)
            {
                char p = Sq[i];
                if (p != '\0')
                {
                    h ^= Zobrist.Table[Zobrist.PieceIndex(p) * 90 + i];
                }
            }
            if (Side == Black) h ^= Zobrist.Side;
            return h;
        }

        // ---------- 走子 ----------
        public void ApplyUci(string mv)
        {
            int frm;
            int to;
            ParseUci(mv, out frm, out to);
            Apply(frm, to);
        }

        public char Apply(int frm, int to)
        {
            char p = Sq[frm];
            if (p == '\0') throw new InvalidOperationException("empty from " + frm);
            char cap = Sq[to];
            int pi = Zobrist.PieceIndex(p) * 90;
            ulong h = Hash ^ Zobrist.Side;
            h ^= Zobrist.Table[pi + frm];
            if (cap != '\0') h ^= Zobrist.Table[Zobrist.PieceIndex(cap) * 90 + to];
            h ^= Zobrist.Table[pi + to];
            Sq[frm] = '\0';
            Sq[to] = p;
            Hash = h;
            Side = (Side == Red) ? Black : Red;
            History.Add(h);
            return cap;
        }

        public bool IsRepetition(int times)
        {
            int n = 0;
            for (int i = 0; i < History.Count; i++)
            {
                if (History[i] == Hash) n++;
            }
            return n >= times;
        }

        // ---------- 攻击 / 将军 ----------
        public int KingSq(char color)
        {
            char target = color == Red ? 'K' : 'k';
            for (int i = 0; i < 90; i++)
            {
                if (Sq[i] == target) return i;
            }
            return -1;
        }

        public bool KingFacing()
        {
            int rk = KingSq(Red);
            int bk = KingSq(Black);
            if (rk < 0 || bk < 0) return false;
            if ((rk % 9) != (bk % 9)) return false;
            int lo = Math.Min(rk, bk);
            int hi = Math.Max(rk, bk);
            for (int i = lo + 9; i < hi; i += 9)
            {
                if (Sq[i] != '\0') return false;
            }
            return true;
        }

        /// <summary>sq 是否被 byColor 方攻击。</summary>
        public bool Attacked(int sq, char byColor)
        {
            int f = PyMod(sq, 9);
            int r = PyFloorDiv(sq, 9);
            char[] b = Sq;

            // 车 / 炮：沿四条线扫描，第一个挡子若是车则被攻击，第二个挡子若是炮则被攻击
            for (int d = 0; d < 4; d++)
            {
                int nf = f + OrthoF[d];
                int nr = r + OrthoR[d];
                bool screened = false;
                while (InBoard(nf, nr))
                {
                    char p = b[nr * 9 + nf];
                    if (p != '\0')
                    {
                        char up = char.ToUpperInvariant(p);
                        bool same = ColorOf(p) == byColor;
                        if (!screened)
                        {
                            if (same && up == 'R') return true;
                            screened = true;
                        }
                        else
                        {
                            if (same && up == 'C') return true;
                            break;
                        }
                    }
                    nf += OrthoF[d];
                    nr += OrthoR[d];
                }
            }

            // 马：目标格反向找马，马腿按马自身位置算
            char kn = byColor == Red ? 'N' : 'n';
            for (int k = 0; k < 8; k++)
            {
                int nf = f + KnightF[k];
                int nr = r + KnightR[k];
                if (!InBoard(nf, nr) || b[nr * 9 + nf] != kn) continue;
                int legf;
                int legr;
                if (Math.Abs(KnightF[k]) == 2)
                {
                    legf = nf - (KnightF[k] > 0 ? 1 : -1);
                    legr = nr;
                }
                else
                {
                    legf = nf;
                    legr = nr - (KnightR[k] > 0 ? 1 : -1);
                }
                if (b[legr * 9 + legf] == '\0') return true;
            }

            // 兵 / 卒：反查"能走到 sq 的那个兵"。
            // 红兵向前（rank+1），能吃到 sq 的红兵在 sq 下方一格（rank-1）；
            // 黑卒向前（rank-1），能吃到 sq 的黑卒在 sq 上方一格（rank+1）。
            char pp = byColor == Red ? 'P' : 'p';
            int fwd = byColor == Red ? -1 : 1;
            for (int k = 0; k < 3; k++)
            {
                int df = k == 0 ? 0 : (k == 1 ? 1 : -1);
                int dr = k == 0 ? fwd : 0;
                int nf = f + df;
                int nr = r + dr;
                if (InBoard(nf, nr) && b[nr * 9 + nf] == pp)
                {
                    if (dr == 0 && !CrossedRiver(byColor, r)) continue;
                    return true;
                }
            }

            // 将 / 帅（贴脸）
            char kk = byColor == Red ? 'K' : 'k';
            for (int d = 0; d < 4; d++)
            {
                int nf = f + OrthoF[d];
                int nr = r + OrthoR[d];
                if (InBoard(nf, nr) && b[nr * 9 + nf] == kk) return true;
            }

            // 仕 / 士
            char aa = byColor == Red ? 'A' : 'a';
            for (int d = 0; d < 4; d++)
            {
                int nf = f + DiagF[d];
                int nr = r + DiagR[d];
                if (InBoard(nf, nr) && b[nr * 9 + nf] == aa) return true;
            }

            // 相 / 象
            char bb = byColor == Red ? 'B' : 'b';
            for (int d = 0; d < 4; d++)
            {
                int nf = f + ElephF[d];
                int nr = r + ElephR[d];
                if (!InBoard(nf, nr) || b[nr * 9 + nf] != bb) continue;
                if (b[(r + ElephR[d] / 2) * 9 + (f + ElephF[d] / 2)] == '\0') return true;
            }

            return false;
        }

        public bool InCheck(char color)
        {
            int k = KingSq(color);
            if (k < 0) return true;
            return Attacked(k, color == Red ? Black : Red);
        }

        // ---------- 着法生成 ----------
        public List<string> GenMoves()
        {
            return GenMoves(true);
        }

        public List<string> GenMoves(bool legalOnly)
        {
            char me = Side;
            List<int> froms = new List<int>(64);
            List<int> tos = new List<int>(64);
            List<int> dst = new List<int>(24);
            for (int i = 0; i < 90; i++)
            {
                char p = Sq[i];
                if (p == '\0' || ColorOf(p) != me) continue;
                dst.Clear();
                GenPiece(i, p, dst);
                for (int j = 0; j < dst.Count; j++)
                {
                    froms.Add(i);
                    tos.Add(dst[j]);
                }
            }

            List<string> res = new List<string>(froms.Count);
            for (int m = 0; m < froms.Count; m++)
            {
                int frm = froms[m];
                int to = tos[m];
                if (!legalOnly)
                {
                    res.Add(ToUci(frm, to));
                    continue;
                }
                Board b = Copy();
                b.Apply(frm, to);
                if (!b.KingFacing() && !b.Attacked(b.KingSq(me), b.Side))
                {
                    res.Add(ToUci(frm, to));
                }
            }
            return res;
        }

        private bool Push(List<int> dst, int frm, char me, int nf, int nr)
        {
            if (!InBoard(nf, nr)) return false;
            char t = Sq[nr * 9 + nf];
            if (t == '\0')
            {
                dst.Add(nr * 9 + nf);
                return true;
            }
            if (ColorOf(t) != me) dst.Add(nr * 9 + nf);
            return false;
        }

        private void GenPiece(int i, char p, List<int> dst)
        {
            int f = i % 9;
            int r = i / 9;
            char me = ColorOf(p);
            char up = char.ToUpperInvariant(p);

            if (up == 'K')
            {
                for (int d = 0; d < 4; d++)
                {
                    int nf = f + OrthoF[d];
                    int nr = r + OrthoR[d];
                    if (!IsPalaceFile(nf)) continue;
                    if ((me == Red && nr >= 0 && nr <= 2) || (me == Black && nr >= 7 && nr <= 9))
                    {
                        Push(dst, i, me, nf, nr);
                    }
                }
            }
            else if (up == 'A')
            {
                for (int d = 0; d < 4; d++)
                {
                    int nf = f + DiagF[d];
                    int nr = r + DiagR[d];
                    if (!IsPalaceFile(nf)) continue;
                    if ((me == Red && nr >= 0 && nr <= 2) || (me == Black && nr >= 7 && nr <= 9))
                    {
                        Push(dst, i, me, nf, nr);
                    }
                }
            }
            else if (up == 'B')
            {
                for (int d = 0; d < 4; d++)
                {
                    int nf = f + ElephF[d];
                    int nr = r + ElephR[d];
                    if (!InBoard(nf, nr)) continue;
                    if ((me == Red && nr > 4) || (me == Black && nr < 5)) continue;
                    if (Sq[(r + ElephR[d] / 2) * 9 + (f + ElephF[d] / 2)] == '\0')
                    {
                        Push(dst, i, me, nf, nr);
                    }
                }
            }
            else if (up == 'N')
            {
                // 马腿：先查阻挡，再走
                for (int d = 0; d < 8; d++)
                {
                    int lf;
                    int lr;
                    if (Math.Abs(KnightF[d]) == 2)
                    {
                        lf = f + (KnightF[d] > 0 ? 1 : -1);
                        lr = r;
                    }
                    else
                    {
                        lf = f;
                        lr = r + (KnightR[d] > 0 ? 1 : -1);
                    }
                    if (!InBoard(lf, lr) || Sq[lr * 9 + lf] != '\0') continue;
                    Push(dst, i, me, f + KnightF[d], r + KnightR[d]);
                }
            }
            else if (up == 'R')
            {
                for (int d = 0; d < 4; d++)
                {
                    int nf = f + OrthoF[d];
                    int nr = r + OrthoR[d];
                    while (InBoard(nf, nr))
                    {
                        char t = Sq[nr * 9 + nf];
                        if (t == '\0')
                        {
                            dst.Add(nr * 9 + nf);
                        }
                        else
                        {
                            if (ColorOf(t) != me) dst.Add(nr * 9 + nf);
                            break;
                        }
                        nf += OrthoF[d];
                        nr += OrthoR[d];
                    }
                }
            }
            else if (up == 'C')
            {
                for (int d = 0; d < 4; d++)
                {
                    int nf = f + OrthoF[d];
                    int nr = r + OrthoR[d];
                    bool screened = false;
                    while (InBoard(nf, nr))
                    {
                        char t = Sq[nr * 9 + nf];
                        if (!screened)
                        {
                            if (t == '\0') dst.Add(nr * 9 + nf);
                            else screened = true;
                        }
                        else
                        {
                            if (t != '\0')
                            {
                                if (ColorOf(t) != me) dst.Add(nr * 9 + nf);
                                break;
                            }
                        }
                        nf += OrthoF[d];
                        nr += OrthoR[d];
                    }
                }
            }
            else if (up == 'P')
            {
                int dr = me == Red ? 1 : -1;
                Push(dst, i, me, f, r + dr);
                if (CrossedRiver(me, r))
                {
                    Push(dst, i, me, f - 1, r);
                    Push(dst, i, me, f + 1, r);
                }
            }
        }

        // ---------- 工具 ----------
        public static bool InBoard(int f, int r)
        {
            return f >= 0 && f <= 8 && r >= 0 && r <= 9;
        }

        public static char ColorOf(char p)
        {
            return char.IsUpper(p) ? Red : Black;
        }

        public static bool CrossedRiver(char color, int rank)
        {
            return color == Red ? rank >= 5 : rank <= 4;
        }

        public static bool IsPalaceFile(int f)
        {
            return f == PalaceFiles[0] || f == PalaceFiles[1] || f == PalaceFiles[2];
        }

        public static string ToUci(int frm, int to)
        {
            StringBuilder sb = new StringBuilder(4);
            sb.Append(Files[frm % 9]);
            sb.Append((char)('0' + frm / 9));
            sb.Append(Files[to % 9]);
            sb.Append((char)('0' + to / 9));
            return sb.ToString();
        }

        public static void ParseUci(string mv, out int frm, out int to)
        {
            frm = (mv[1] - '0') * 9 + Files.IndexOf(mv[0]);
            to = (mv[3] - '0') * 9 + Files.IndexOf(mv[2]);
        }

        public static bool IsUciMove(string mv)
        {
            if (mv == null || mv.Length != 4) return false;
            return Files.IndexOf(mv[0]) >= 0 && Files.IndexOf(mv[2]) >= 0
                   && mv[1] >= '0' && mv[1] <= '9' && mv[3] >= '0' && mv[3] <= '9';
        }

        /// <summary>Python 的 % 语义（结果符号跟除数），用于复刻负下标行为。</summary>
        private static int PyMod(int a, int b)
        {
            int m = a % b;
            return m < 0 ? m + b : m;
        }

        private static int PyFloorDiv(int a, int b)
        {
            return (a - PyMod(a, b)) / b;
        }

        public override string ToString()
        {
            StringBuilder sb = new StringBuilder();
            for (int r = 9; r >= 0; r--)
            {
                for (int f = 0; f < 9; f++)
                {
                    if (f > 0) sb.Append(' ');
                    char p = Sq[r * 9 + f];
                    sb.Append(p == '\0' ? '.' : p);
                }
                sb.Append('\n');
            }
            return sb.ToString();
        }
    }
}
