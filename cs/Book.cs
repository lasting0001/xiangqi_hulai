// 棋谱先验表：读 tools/convert_book.py 产出的 book.bin。
//
// 布局是"排序键 + 偏移 + 平行数组"，查询走 Array.BinarySearch：
//   61,860 个局面 / 105,538 个着法条目，常驻约 1.1 MB。
// 对比 Python 的 dict-of-Counter（约 40-60 MB），这是 C# 版省内存的主要来源。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Hulai
{
    internal sealed class Book
    {
        private const string Magic = "HNBOOK1\u0000";

        public ulong[] Keys;
        public int[] Offsets;
        public ushort[] Moves;
        public int[] Counts;
        public int States;
        public string Source;

        public bool Loaded
        {
            get { return Keys != null && States > 0; }
        }

        /// <summary>
        /// 优先 exe 同级 data/book.bin，其次内置资源 book.bin.gz。
        /// 显式指定了路径却不存在时**不**回落到内置表——那是调用方明确指了另一个文件，
        /// 静默换成内置表会让人以为加载成功了（Python 版同样处理）。
        /// </summary>
        public static Book Load(string explicitPath)
        {
            Book b = new Book();

            bool auto = string.IsNullOrEmpty(explicitPath) || explicitPath == "auto";
            string path = explicitPath;
            if (auto)
            {
                path = Path.Combine(Win.DataDir(), "book.bin");
                if (!File.Exists(path)) path = null;
            }

            if (path != null && File.Exists(path))
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    b.ReadFrom(fs);
                }
                b.Source = path;
                return b;
            }

            if (!auto)
            {
                b.Source = null;
                return b;
            }

            Stream res = Win.OpenResource("book.bin.gz");
            if (res != null)
            {
                using (res)
                using (GZipStream gz = new GZipStream(res, CompressionMode.Decompress))
                {
                    b.ReadFrom(gz);
                }
                b.Source = "embedded";
                return b;
            }

            b.Source = null;
            return b;
        }

        private void ReadFrom(Stream s)
        {
            using (BinaryReader r = new BinaryReader(s, Encoding.ASCII))
            {
                byte[] magic = r.ReadBytes(8);
                string got = Encoding.ASCII.GetString(magic, 0, 7);
                if (got != "HNBOOK1") throw new InvalidDataException("book magic mismatch: " + got);

                int n = r.ReadInt32();
                if (n < 0 || n > 50000000) throw new InvalidDataException("book states out of range");

                ulong[] keys = new ulong[n];
                for (int i = 0; i < n; i++) keys[i] = r.ReadUInt64();

                int[] offs = new int[n + 1];
                for (int i = 0; i <= n; i++) offs[i] = r.ReadInt32();

                int m = offs[n];
                if (m < 0) throw new InvalidDataException("book offsets corrupted");

                ushort[] moves = new ushort[m];
                for (int i = 0; i < m; i++) moves[i] = r.ReadUInt16();

                int[] counts = new int[m];
                for (int i = 0; i < m; i++) counts[i] = (int)r.ReadUInt32();

                Keys = keys;
                Offsets = offs;
                Moves = moves;
                Counts = counts;
                States = n;
            }
        }

        public int Find(ulong hash)
        {
            if (Keys == null) return -1;
            int idx = Array.BinarySearch(Keys, hash);
            return idx >= 0 ? idx : -1;
        }

        public bool TrySlice(ulong hash, out int lo, out int hi)
        {
            int idx = Find(hash);
            if (idx < 0)
            {
                lo = 0;
                hi = 0;
                return false;
            }
            lo = Offsets[idx];
            hi = Offsets[idx + 1];
            return hi > lo;
        }

        public int CountOf(ulong hash, int moveId)
        {
            int lo;
            int hi;
            if (!TrySlice(hash, out lo, out hi)) return 0;
            for (int i = lo; i < hi; i++)
            {
                if (Moves[i] == moveId) return Counts[i];
            }
            return 0;
        }

        public int Total(ulong hash)
        {
            int lo;
            int hi;
            if (!TrySlice(hash, out lo, out hi)) return 0;
            int sum = 0;
            for (int i = lo; i < hi; i++) sum += Counts[i];
            return sum;
        }

        public static int MoveId(string mv)
        {
            int frm;
            int to;
            Board.ParseUci(mv, out frm, out to);
            return frm * 90 + to;
        }
    }
}
