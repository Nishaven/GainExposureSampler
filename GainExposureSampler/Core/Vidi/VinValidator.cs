// ============================================================
// 文件：VinValidator.cs
// 模块：Core/Vidi（VIN 码国标校验）
// 说明：对 ViDi Blue-Read 读出的字符串做「VIN 码编译规则」校验，判定识别结果是否正确。
//       两套算法移植自参考工程 SmartVisionSystem/VisionCore/VINCodeValidation.cs：
//         ① 17 位完整 VIN：ISO 3779 位置加权求和模 11 比对第 9 位校验位，再检查年份码；
//         ② 7 位短码：第 1 位为校验位，后 6 位 × 权值 7~2 求和模 11（余 10 → X）。
//       移植时的整理：
//       - 返回值由 bool 改为「是否通过 + 判定原因」，供表格「判定说明」列使用；
//       - 校验前统一规范化（去首尾空白、转大写、剔除 OCR 占位符 * 与 ?）——参考工程 17 位分支
//         只剔除 *，读到 ? 时会错位；并补充 VIN 禁用字符 I/O/Q 检查；
//       - 年份码规则提供两种（VinRuleMode）：校验位算法完全相同，仅年份码位置与码表不同。
//         · Standard（国标，默认）：年份码在第 10 位，标准码表（2023=P, 2024=R, 2025=S, 2026=T）。
//           依据：ISO 3779 / GB 16735，以及产线日志中的真实 VIN（如 LMGMB1S84P1034526：
//           第 10 位 P = 2023 款，第 11 位 1 为工厂码），已由 SelfTest 做回归验证。
//         · Reference（参考工程原样）：年份码查第 11 位、码表 (年份-2000) 取模，仅供与产线
//           程序行为对照——对上述真实 VIN 会误判「年份码不符」。
// ============================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GainExposureSampler.Core.Vidi
{
    /// <summary>校验结论</summary>
    public enum VinVerdict
    {
        /// <summary>校验通过</summary>
        Ok,
        /// <summary>有效字符为空</summary>
        Empty,
        /// <summary>有效长度既不是 17 位也不是 7 位</summary>
        LengthMismatch,
        /// <summary>含 VIN 禁用字符（I/O/Q 或非字母数字）</summary>
        InvalidChar,
        /// <summary>校验位不符</summary>
        CheckDigitMismatch,
        /// <summary>年份码不在允许窗口内（仅 17 位）</summary>
        YearCodeMismatch
    }

    /// <summary>17 位 VIN 的年份码规则</summary>
    public enum VinRuleMode
    {
        /// <summary>国标（默认）：年份码在第 10 位，标准码表（2001='1'，2010='A'，2023='P'…）</summary>
        Standard,
        /// <summary>参考工程原样：年份码查第 11 位，码表按 (年份-2000) 取模（仅供对照）</summary>
        Reference
    }

    /// <summary>单次校验的完整结果</summary>
    public sealed class VinCheckResult
    {
        /// <summary>是否通过</summary>
        public bool IsOk;
        /// <summary>结论枚举</summary>
        public VinVerdict Verdict;
        /// <summary>命中的规则：17 / 7 / 0（未命中）</summary>
        public int Kind;
        /// <summary>规范化后的有效字符串（去占位符、大写）</summary>
        public string Code = string.Empty;
        /// <summary>判定说明（可直接写入表格）</summary>
        public string Reason = string.Empty;
    }

    /// <summary>VIN 码国标校验器（无状态，线程安全）</summary>
    public static class VinValidator
    {
        // 车型年份代码表（30 年一循环）：数字 1~9 + 21 个字母（不含 VIN 禁用的 I/O/Q/U/Z）
        const string YearString = "123456789ABCDEFGHJKLMNPRSTVWXY";
        static readonly char[] ForbiddenChars = { 'I', 'O', 'Q' };

        /// <summary>规则说明文本（写入汇总表，便于追溯）</summary>
        public static string RuleText(VinRuleMode mode, bool checkYear)
        {
            string head = "17 位 ISO 3779 加权校验（第 9 位校验位）";
            string year = !checkYear ? "；年份码检查未启用"
                : mode == VinRuleMode.Reference
                    ? "；年份码按参考工程原样查第 11 位、码表 (年份-2000) 循环，窗口 当前年-4~+2"
                    : "；年份码按国标查第 10 位、标准码表（2023=P, 2024=R, 2025=S, 2026=T），窗口 当前年-4~+2";
            return head + year + "；7 位短码 mod-11";
        }

        /// <summary>
        /// 校验 OCR 读出的 VIN 字符串。
        /// </summary>
        /// <param name="raw">读出的原始串，可含未识别占位符 * / ?</param>
        /// <param name="checkYear">是否检查年份码（默认 true；样件车龄超出窗口时会被判否）</param>
        /// <param name="mode">年份码规则（默认国标）</param>
        public static VinCheckResult Validate(string raw, bool checkYear = true, VinRuleMode mode = VinRuleMode.Standard)
        {
            VinCheckResult r = new VinCheckResult();
            string code = Normalize(raw);
            r.Code = code;

            if (code.Length == 0) return Fail(r, VinVerdict.Empty, "识别结果为空");
            if (code.Length == 17) { r.Kind = 17; return Validate17(code, checkYear, mode, r); }
            if (code.Length == 7) { r.Kind = 7; return Validate7(code, r); }
            return Fail(r, VinVerdict.LengthMismatch, "长度不符（有效 " + code.Length + " 位，应为 17 位或 7 位）");
        }

        /// <summary>规范化：去首尾空白、转大写、剔除占位符 * 与 ?</summary>
        public static string Normalize(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            StringBuilder sb = new StringBuilder(raw.Length);
            foreach (char c in raw.Trim().ToUpperInvariant())
            {
                if (c == '*' || c == '?' || char.IsWhiteSpace(c)) continue;
                sb.Append(c);
            }
            return sb.ToString();
        }

        static VinCheckResult Fail(VinCheckResult r, VinVerdict v, string reason)
        {
            r.IsOk = false;
            r.Verdict = v;
            r.Reason = reason;
            return r;
        }

        // ---------------- 17 位：ISO 3779 加权校验 + 年份码 ----------------
        static VinCheckResult Validate17(string code, bool checkYear, VinRuleMode mode, VinCheckResult r)
        {
            foreach (char c in code)
            {
                if (Array.IndexOf(ForbiddenChars, c) >= 0)
                    return Fail(r, VinVerdict.InvalidChar, "含 VIN 禁用字符 '" + c + "'");
                if (!(c >= '0' && c <= '9') && !(c >= 'A' && c <= 'Z'))
                    return Fail(r, VinVerdict.InvalidChar, "含非法字符 '" + c + "'");
            }

            byte[] b = Encoding.ASCII.GetBytes(code);
            int total = 0;
            for (int i = 0; i < 17; i++)
            {
                // 字符转数值：A~H=1~8，J~R=1~9（跳过 I/O/Q），S~Z=2~9
                int temp = b[i] - 48;
                if (temp > 9) temp -= 16;
                if (temp > 9) temp -= 9;
                if (temp > 9) temp -= 8;
                // 第 9 位（索引 8）是校验位本身，不参与加权和
                if (i == 8) temp = 0;
                // 权值序列 8,7,6,5,4,3,2,10,0,9,8,7,6,5,4,3,2
                int site = 9 - (i + 1) % 10;
                if (site == 1) site = 10;
                total += site * temp;
            }

            int expected = total % 11;
            int actual = b[8] - 48;
            if (actual > 9) actual = 10;
            if (expected != actual)
                return Fail(r, VinVerdict.CheckDigitMismatch,
                    "校验位错误（第 9 位应为 '" + (expected == 10 ? "X" : expected.ToString(CultureInfo.InvariantCulture)) + "'，读出 '" + code[8] + "'）");

            if (checkYear)
            {
                // 国标：第 10 位（索引 9）是年份码，码表 2001 年起 30 年循环；
                // 参考工程原样：查第 11 位（索引 10），码表按 (年份-2000) 取模。
                int yearIndex, yearPos;
                if (mode == VinRuleMode.Reference) { yearIndex = (DateTime.Now.Year - 2000) % 30; yearPos = 10; }
                else { yearIndex = (DateTime.Now.Year - 2001) % 30; yearPos = 9; }
                HashSet<char> allowed = new HashSet<char>();
                for (int d = -4; d <= 2; d++) allowed.Add(YearChar(yearIndex + d));
                if (!allowed.Contains(code[yearPos]))
                    return Fail(r, VinVerdict.YearCodeMismatch,
                        "年份码不符（第 " + (yearPos + 1) + " 位 '" + code[yearPos] + "' 不在 " + DateTime.Now.Year + " 年前 4 年至后 2 年范围内）");
            }

            r.IsOk = true;
            r.Verdict = VinVerdict.Ok;
            r.Reason = checkYear ? "校验通过（17 位 ISO 3779 加权校验位 + 年份码）" : "校验通过（17 位 ISO 3779 加权校验位，未检查年份码）";
            return r;
        }

        /// <summary>按索引从 30 年循环代码表取字符，负索引安全环绕</summary>
        static char YearChar(int rawIndex)
        {
            int len = YearString.Length;
            int safe = ((rawIndex % len) + len) % len;
            return YearString[safe];
        }

        // ---------------- 7 位：mod-11 短码 ----------------
        static VinCheckResult Validate7(string code, VinCheckResult r)
        {
            // 第 2~7 位分别乘以权值 7~2 后求和
            int total = 0;
            for (int i = 1; i < 7; i++)
            {
                int v = CharToInt(code[i]);
                if (v == Invalid)
                    return Fail(r, VinVerdict.InvalidChar, "含非法字符 '" + code[i] + "'（第 " + (i + 1) + " 位）");
                total += v * (8 - i);
            }
            int cv = CharToInt(code[0]);
            if (cv == Invalid)
                return Fail(r, VinVerdict.InvalidChar, "含非法字符 '" + code[0] + "'（校验位）");

            int expected = total % 11;
            bool ok = expected == 10 ? code[0] == 'X' : cv == expected;
            if (!ok)
                return Fail(r, VinVerdict.CheckDigitMismatch,
                    "校验位错误（第 1 位应为 '" + (expected == 10 ? "X" : expected.ToString(CultureInfo.InvariantCulture)) + "'，读出 '" + code[0] + "'）");

            r.IsOk = true;
            r.Verdict = VinVerdict.Ok;
            r.Reason = "校验通过（7 位短码 mod-11）";
            return r;
        }

        const int Invalid = 999;

        /// <summary>
        /// 短码单字符转数值（与参考工程 charToInt 完全一致的级联映射）：
        /// 数字按面值；大写字母（排除 I/O/Q）经级联减法映射；其它返回 999 表示非法。
        /// </summary>
        static int CharToInt(char c)
        {
            int temp = c;
            if (temp >= 48 && temp <= 57) return c - 48;
            if (temp >= 65 && temp <= 90 && temp != 73 && temp != 79 && temp != 81)
            {
                temp = c - 48;
                if (temp > 9) temp -= 16; else return temp;
                if (temp > 9) temp -= 1; else return temp;
                if (temp > 9) temp -= 9; else return temp;
                if (temp > 5) temp -= 1; else return temp;
                if (temp > 6) temp -= 1; else return temp;
                if (temp > 9) { temp -= 9; return temp; }
                return temp;
            }
            return Invalid;
        }

        // ---------------- 自测 ----------------
        /// <summary>
        /// 自测（仅输出失败项，末行为汇总）：
        /// ① 用独立的 ISO 3779 标准实现（查表法）交叉验证 17 位加权算法的移植是否忠实；
        /// ② 两种年份码规则各自构造样例验证通过与窗口外失败；
        /// ③ 用产线日志中的真实 VIN 做回归（国标规则必须通过，参考原样规则的误判如实列出）；
        /// ④ 7 位短码、占位符剔除、长度/禁用字符/校验位各失败分支。
        /// </summary>
        public static List<string> SelfTest()
        {
            List<string> lines = new List<string>();
            int pass = 0, fail = 0;
            Action<bool, string> check = (ok, name) =>
            {
                if (ok) pass++;
                else { fail++; lines.Add("  [FAIL] " + name); }
            };

            int idxStd = (DateTime.Now.Year - 2001) % 30;
            int idxRef = (DateTime.Now.Year - 2000) % 30;

            // ① + ②：7 个 WMI 前缀 × 窗口内 7 个年份码 × 两种规则
            string[] wm = { "LSGBB54U", "1M8GDM9A", "LFV3A23C", "WBA3B1C5", "LVSGBB54", "JTDKB20U", "WP0ZZZ99" };
            foreach (string w in wm)
            {
                for (int d = -4; d <= 2; d++)
                {
                    // —— 国标规则：年份码在第 10 位，第 11 位给一个非年份字符（工厂码 1）——
                    //    结构：WMI(8) + 校验位(1) + 年份码(1) + "1"(工厂码) + 流水号(6) = 17 位
                    char yearS = YearChar(idxStd + d);
                    string vinS = w + IsoCheckDigit(w + "0" + yearS + "1123456") + yearS + "1123456";
                    VinCheckResult okS = Validate(vinS);
                    check(okS.IsOk && okS.Kind == 17, "国标 17位通过 " + vinS + " → " + okS.Reason);
                    // 改任一其它校验位数字 → 校验位错误
                    for (char alt = '0'; alt <= '9'; alt += (char)3)
                    {
                        if (alt == vinS[8]) continue;
                        string badS = w + alt + yearS + "1123456";
                        VinCheckResult r = Validate(badS);
                        check(!r.IsOk && r.Verdict == VinVerdict.CheckDigitMismatch, "国标 校验位错误 " + badS + " → " + r.Reason);
                    }
                    // 小写 + 占位符 + 首尾空白，规范化后应等价通过
                    VinCheckResult messy = Validate(" " + (w + vinS[8]).ToLowerInvariant() + "*" + yearS + "?1123456 ");
                    check(messy.IsOk && messy.Code == vinS, "规范化后通过 " + vinS);
                    // 关闭年份检查同样通过
                    check(Validate(vinS, false).IsOk, "关闭年份检查通过 " + vinS);

                    // —— 参考原样规则：年份码在第 11 位 ——
                    //    结构：WMI(8) + 校验位(1) + "1"(第 10 位) + 年份码(1) + 流水号(6) = 17 位
                    char yearR = YearChar(idxRef + d);
                    string vinR = w + IsoCheckDigit(w + "0" + "1" + yearR + "123456") + "1" + yearR + "123456";
                    VinCheckResult okR = Validate(vinR, true, VinRuleMode.Reference);
                    check(okR.IsOk && okR.Kind == 17, "参考原样 17位通过 " + vinR + " → " + okR.Reason);
                    // 同一个码在国标规则下：第 10 位是 '1'（2001 款），应判年份码不符
                    VinCheckResult sameS = Validate(vinR);
                    check(!sameS.IsOk && sameS.Verdict == VinVerdict.YearCodeMismatch, "同码在国标规则下年份码不符 " + vinR + " → " + sameS.Reason);
                }
            }

            // 年份码窗口之外（两种规则）
            {
                char outS = YearChar(idxStd + 4);
                string vinS = "LSGBB54U" + IsoCheckDigit("LSGBB54U0" + outS + "1123456") + outS + "1123456";
                VinCheckResult r = Validate(vinS);
                check(!r.IsOk && r.Verdict == VinVerdict.YearCodeMismatch, "国标 窗口外 " + vinS + " → " + r.Reason);
                check(Validate(vinS, false).IsOk, "国标 窗口外关闭年份检查后通过");

                char outR = YearChar(idxRef + 4);
                string vinR = "LSGBB54U" + IsoCheckDigit("LSGBB54U01" + outR + "123456") + "1" + outR + "123456";
                VinCheckResult rr = Validate(vinR, true, VinRuleMode.Reference);
                check(!rr.IsOk && rr.Verdict == VinVerdict.YearCodeMismatch, "参考原样 窗口外 " + vinR + " → " + rr.Reason);
            }

            // ③ 产线日志中的真实 VIN 回归：国标规则必须通过（校验位 + 第 10 位年份码）；
            //    参考原样规则对它们会判「年份码不符」（第 11 位是工厂码 1），如实记录为「参考规则误判」清单。
            string[] real =
            {
                "LMGMB1S84P1034526", "LMGMB1S8XP1034496", "LMGJU3G85R1036810", "LMGKD1S89S1S00047",
                "LMGNB3S81T1007794", "LMGAE3G80T1002651",
            };
            int refMiss = 0;
            foreach (string vin in real)
            {
                VinCheckResult s = Validate(vin);
                check(s.IsOk, "真实 VIN 国标通过 " + vin + " → " + s.Reason);
                VinCheckResult rf = Validate(vin, true, VinRuleMode.Reference);
                if (!rf.IsOk) refMiss++;
            }
            if (refMiss > 0) lines.Add("  [参考规则误判] 以下 " + refMiss + " 个真实 VIN 在「参考工程原样」规则下被判否（年份码查的是第 11 位工厂码）：");
            foreach (string vin in real)
            {
                VinCheckResult rf = Validate(vin, true, VinRuleMode.Reference);
                if (!rf.IsOk) lines.Add("      " + vin + " → " + rf.Reason);
            }

            // ④ 长度 / 禁用字符 / 空串 / 占位符 / 大小写 / 7 位短码
            check(Validate("LSGBB54U08Y12345").Verdict == VinVerdict.LengthMismatch, "长度不符(15位)");
            VinCheckResult ph = Validate(" LS*GBB54U0?8Y123456 ");
            check(ph.Code == "LSGBB54U08Y123456", "规范化剔除 * ? 与空白 → " + ph.Code);
            check(Validate("").Verdict == VinVerdict.Empty && Validate("***").Verdict == VinVerdict.Empty, "空串/全占位符 → Empty");
            check(Validate("LSGBB54UI8Y123456").Verdict == VinVerdict.InvalidChar, "17位含禁用字符 I → InvalidChar");
            check(Validate("LSGBB54U08Y12345O").Verdict == VinVerdict.InvalidChar, "17位含禁用字符 O → InvalidChar");
            check(Validate("lsgbb54u08y123456").Code == "LSGBB54U08Y123456", "小写自动转大写");
            check(Validate("0123456").IsOk && Validate("0123456").Kind == 7, "7位通过 0123456");
            check(!Validate("1123456").IsOk && Validate("1123456").Verdict == VinVerdict.CheckDigitMismatch, "7位校验位错误 1123456");
            check(Validate("0K23456").IsOk, "7位字母映射 K=1 → 0K23456 通过");
            check(Validate("0I23456").Verdict == VinVerdict.InvalidChar, "7位含 I → InvalidChar");

            lines.Add(fail == 0
                ? "VINTTEST: PASS " + pass + " 项全部通过"
                : "VINTTEST: FAIL 失败 " + fail + " 项（通过 " + pass + " 项）");
            return lines;
        }

        static readonly Dictionary<char, int> IsoTable = BuildIsoTable();

        static Dictionary<char, int> BuildIsoTable()
        {
            Dictionary<char, int> t = new Dictionary<char, int>();
            for (char c = '0'; c <= '9'; c++) t[c] = c - '0';
            string letters = "ABCDEFGHJKLMNPRSTUVWXYZ";   // 跳过 I O Q
            int[] vals = { 1, 2, 3, 4, 5, 6, 7, 8, 1, 2, 3, 4, 5, 7, 9, 2, 3, 4, 5, 6, 7, 8, 9 };
            for (int i = 0; i < letters.Length; i++) t[letters[i]] = vals[i];
            return t;
        }

        /// <summary>独立的 ISO 3779 标准实现（查表法），仅用于自测交叉验证</summary>
        static char IsoCheckDigit(string vin17)
        {
            int[] w = { 8, 7, 6, 5, 4, 3, 2, 10, 0, 9, 8, 7, 6, 5, 4, 3, 2 };
            int sum = 0;
            for (int i = 0; i < 17; i++) sum += IsoTable[char.ToUpperInvariant(vin17[i])] * w[i];
            int m = sum % 11;
            return m == 10 ? 'X' : (char)('0' + m);
        }
    }
}
