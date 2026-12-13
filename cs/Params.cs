// 分桶参数 (T, w_b, tau)。对应 data/params.json。
//
// 默认值直接编进 exe，保证单文件零配置可用；exe 同级 data/params.json 存在时覆盖。
// 这里不做通用 JSON 解析——只需要从固定形状里取 3 个桶的 3 个数字，
// 用"定位对象 → 定位键 → 读数字"的定点扫描，失败就静默回落默认值。

using System;
using System.Collections.Generic;
using System.Globalization;

namespace Hulai
{
    internal sealed class BucketParams
    {
        public double T;
        public double Wb;
        public double Tau;

        public BucketParams(double t, double wb, double tau)
        {
            T = t;
            Wb = wb;
            Tau = tau;
        }

        public BucketParams()
        {
        }
    }

    internal static class ParamSet
    {
        private static readonly string[] Names = new string[] { "t1", "t2", "t3" };

        /// <summary>当前拟合结果（data/params.json，2026-12-04）。</summary>
        public static Dictionary<string, BucketParams> Defaults()
        {
            Dictionary<string, BucketParams> d = new Dictionary<string, BucketParams>();
            d["t1"] = new BucketParams(0.6977230453041282, 0.50, 78.4);
            d["t2"] = new BucketParams(0.8102590203531812, 0.50, 70.0);
            d["t3"] = new BucketParams(0.8102590203531812, 0.56, 63.0);
            return d;
        }

        public static Dictionary<string, BucketParams> Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            Dictionary<string, BucketParams> d = new Dictionary<string, BucketParams>();
            for (int i = 0; i < Names.Length; i++)
            {
                string body = ObjectBody(json, Names[i]);
                if (body == null) continue;
                double? t = Number(body, "T");
                double? wb = Number(body, "w_b");
                double? tau = Number(body, "tau");
                if (!t.HasValue || !wb.HasValue || !tau.HasValue) continue;
                d[Names[i]] = new BucketParams(t.Value, wb.Value, tau.Value);
            }
            return d.Count > 0 ? d : null;
        }

        private static string ObjectBody(string json, string key)
        {
            int k = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return null;
            int open = json.IndexOf('{', k);
            if (open < 0) return null;
            int depth = 0;
            for (int i = open; i < json.Length; i++)
            {
                if (json[i] == '{') depth++;
                else if (json[i] == '}')
                {
                    depth--;
                    if (depth == 0) return json.Substring(open, i - open + 1);
                }
            }
            return null;
        }

        private static double? Number(string body, string key)
        {
            int k = body.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return null;
            int colon = body.IndexOf(':', k);
            if (colon < 0) return null;
            int i = colon + 1;
            while (i < body.Length && (body[i] == ' ' || body[i] == '\t' || body[i] == '\r' || body[i] == '\n')) i++;
            int start = i;
            while (i < body.Length)
            {
                char c = body[i];
                if (char.IsDigit(c) || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') i++;
                else break;
            }
            if (i == start) return null;
            double v;
            if (!double.TryParse(body.Substring(start, i - start), NumberStyles.Float,
                                 CultureInfo.InvariantCulture, out v)) return null;
            return v;
        }
    }
}
