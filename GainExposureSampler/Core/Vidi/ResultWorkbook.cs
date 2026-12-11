// ============================================================
// 文件：ResultWorkbook.cs
// 模块：Core/Vidi（识别结果 xlsx 生成）
// 说明：把一次识别任务写成单个 xlsx（3 个 Sheet），零第三方依赖：
//       直接用 .NET Framework 自带的 System.IO.Compression 生成 Office Open XML。
//       表1「图片识别结果清单」：图片名字 / 识别结果 / 是否正确 + 增益曝光、判定说明、耗时；
//       表2「增益×曝光统计与推荐」：各组合正确率排序，顶部给出推荐结论；
//       表3「本次识别汇总」：识别率、正确率、耗时、模型、运行环境、VIN 规则、推荐组合。
//       外部图片来源（非本软件采样输出，全部图片无增益/曝光）时仅导出表1（V码检验结果），
//       增益/曝光缺失以「--」代替，不再输出表2/表3（无组合统计与推荐可言）。
//       不引入 NPOI 的原因：本工程为单文件 exe 部署，NPOI 会带入十余个依赖 DLL 与
//       绑定重定向问题；三表结构固定，手写 OOXML 更轻、更可控。
// ============================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using GainExposureSampler.Logging;

namespace GainExposureSampler.Core.Vidi
{
    /// <summary>识别结果 xlsx 生成器</summary>
    public static class ResultWorkbook
    {
        const string Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        // 单元格样式索引（与 styles.xml 中的 cellXfs 顺序一一对应）
        const int StDefault = 0, StHeader = 1, StPercent = 2, StRecommend = 3, StGood = 4, StBad = 5, StMuted = 6, StRecRow = 7, StRecRowPercent = 8, StNgRow = 9, StNgRowBad = 10;

        sealed class Cell
        {
            public object Value;      // string / double / int / null
            public int Style = StDefault;
        }

        sealed class Sheet
        {
            public string Name;
            public List<List<Cell>> Rows = new List<List<Cell>>();
            public double[] Widths = new double[0];
            public int FreezeRows;          // 冻结的表头行数
            public string AutoFilterRef;    // 自动筛选范围（空则不加）
        }

        /// <summary>样式快捷构造</summary>
        static Cell S(string text, int style) { return new Cell { Value = text ?? string.Empty, Style = style }; }
        static Cell S(string text) { return S(text, StDefault); }
        static Cell N(double value, int style) { return new Cell { Value = value, Style = style }; }
        static Cell N(double value) { return N(value, StDefault); }
        /// <summary>数值缺失（null）以「--」代替（外部来源或个别图片解析失败时）</summary>
        static Cell N(double? value) { return value.HasValue ? N(value.Value) : S("--"); }

        /// <summary>
        /// 生成 xlsx。
        /// </summary>
        /// <param name="s">汇总</param>
        /// <param name="records">逐张记录</param>
        /// <param name="path">输出文件完整路径（目录须已存在）</param>
        public static void Write(RecognitionSummary s, IList<RecognitionRecord> records, string path)
        {
            List<Sheet> sheets = new List<Sheet>();
            sheets.Add(BuildSheet1(s, records));
            if (s.ExternalSource)
            {
                // 外部来源：只保留表1 V码检验结果（增益/曝光缺失已由 BuildSheet1 以「--」代替）
                Log.Info("识别结果按外部来源导出：仅表1（V码检验结果），不输出表2/表3");
            }
            else
            {
                sheets.Add(BuildSheet2(s));
                sheets.Add(BuildSheet3(s, path));
            }

            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                AddEntry(zip, "[Content_Types].xml", BuildContentTypes(sheets.Count));
                AddEntry(zip, "_rels/.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                    "</Relationships>");
                AddEntry(zip, "xl/workbook.xml", BuildWorkbook(sheets));
                AddEntry(zip, "xl/_rels/workbook.xml.rels", BuildWorkbookRels(sheets.Count));
                AddEntry(zip, "xl/styles.xml", BuildStyles());
                for (int i = 0; i < sheets.Count; i++)
                    AddEntry(zip, "xl/worksheets/sheet" + (i + 1) + ".xml", BuildSheetXml(sheets[i]));
            }
        }

        // ---------------- 三张表的内容 ----------------

        static Sheet BuildSheet1(RecognitionSummary s, IList<RecognitionRecord> records)
        {
            Sheet sh = new Sheet { Name = "表1-图片识别结果清单", Widths = new double[] { 6, 42, 12, 14, 28, 12, 46, 10 }, FreezeRows = 1 };
            sh.Rows.Add(new List<Cell> {
                S("序号", StHeader), S("文件名", StHeader), S("增益值", StHeader), S("曝光值", StHeader),
                S("模型识别结果", StHeader), S("OK/NG", StHeader), S("分析评价", StHeader), S("耗时(ms)", StHeader) });
            foreach (RecognitionRecord r in records)
            {
                int outcomeStyle = r.Outcome == RecognitionOutcome.Correct ? StGood
                                 : r.Outcome == RecognitionOutcome.Wrong ? StBad : StMuted;
                sh.Rows.Add(new List<Cell> {
                    N(r.Index), S(r.FileName), N(r.Gain), N(r.Exposure),
                    S(r.ReadText), S(r.OutcomeText, outcomeStyle), S(r.Reason), N(r.TotalMs) });
            }
            sh.AutoFilterRef = "A1:H" + Math.Max(1, sh.Rows.Count);
            return sh;
        }

        static Sheet BuildSheet2(RecognitionSummary s)
        {
            Sheet sh = new Sheet { Name = "表2-增益×曝光统计与推荐", Widths = new double[] { 12, 14, 10, 10, 10, 13, 11, 15, 14 }, FreezeRows = 3 };
            sh.Rows.Add(new List<Cell> { S("推荐结论", StHeader), S(s.RecommendationText, StRecommend) });
            sh.Rows.Add(new List<Cell>());
            sh.Rows.Add(new List<Cell> {
                S("增益值", StHeader), S("曝光值", StHeader), S("图片数", StHeader), S("正确数", StHeader), S("错误数", StHeader),
                S("读取失败数", StHeader), S("正确率", StHeader), S("平均耗时(ms)", StHeader), S("备注", StHeader) });
            foreach (ComboStat c in s.Combos)
            {
                int st = c.Recommended ? StRecRow : StDefault;
                sh.Rows.Add(new List<Cell> {
                    N(c.Gain, st), N(c.Exposure, st), N(c.Total, st), N(c.Correct, st), N(c.Wrong, st), N(c.ReadFail, st),
                    N(c.CorrectRate, c.Recommended ? StRecRowPercent : StPercent), N(Math.Round(c.AvgMs, 1), st),
                    S(c.Recommended ? (s.Recommended.Count > 1 ? "并列推荐" : "推荐") : string.Empty, st) });
            }
            if (s.Combos.Count == 0)
                sh.Rows.Add(new List<Cell> { S(s.RecommendationText, StMuted) });

            sh.Rows.Add(new List<Cell>());
            sh.Rows.Add(new List<Cell> {
                S("说明", StMuted),
                S("排序规则：正确率降序 → 读取失败数升序 → 平均耗时升序。读取失败数含处理异常。" +
                  (s.Unparsed > 0 ? "另有 " + s.Unparsed + " 张图片未能解析出增益/曝光，未计入本表。" : string.Empty), StMuted) });
            sh.AutoFilterRef = "A3:I" + (3 + Math.Max(1, s.Combos.Count));
            return sh;
        }

        static Sheet BuildSheet3(RecognitionSummary s, string outputFile)
        {
            Sheet sh = new Sheet { Name = "表3-本次识别汇总", Widths = new double[] { 24, 96 } };
            sh.Rows.Add(new List<Cell> { S("项目", StHeader), S("值", StHeader) });
            Action<string, Cell> kv = (k, v) => sh.Rows.Add(new List<Cell> { S(k), v });
            Action<string, string> kvs = (k, v) => kv(k, S(v));

            kvs("识别时间", s.StartTime.ToString("yyyy-MM-dd HH:mm:ss") + " ~ " + s.EndTime.ToString("HH:mm:ss"));
            kvs("源文件夹", s.Folder);
            kvs("模型文件", s.ModelPath);
            kvs("模型内读码 Stream 数", s.StreamCount.ToString(CultureInfo.InvariantCulture));
            kvs("计算设备", s.ComputeDevice);
            kvs("ViDi 运行库", s.Runtime);
            kvs("VIN 校验规则", VinValidator.RuleText(s.RuleMode, s.YearCheckEnabled));
            kv("图片总数", N(s.Total));
            kv("正确数", N(s.Correct));
            kv("错误数", N(s.Wrong));
            kv("读取失败数", N(s.ReadFail));
            kv("处理异常数", N(s.Error));
            kv("未能解析增益/曝光的图片数", N(s.Unparsed));
            kv("正确率（正确/总数）", N(s.CorrectRate, StPercent));
            kv("识别率（非读取失败/总数）", N(s.ReadRate, StPercent));
            kv("读出正确率（正确/读出数）", N(s.CorrectOfReadRate, StPercent));
            kv("平均单张耗时 ms", N(Math.Round(s.AvgMs, 1)));
            kv("最长单张耗时 ms", N(s.MaxMs));
            kv("识别耗时（不含模型加载）", N(Math.Round(s.TotalMs / 1000.0, 2)));
            kvs("模型加载耗时 ms", s.ModelLoadMs.ToString(CultureInfo.InvariantCulture));
            kvs("是否中途停止", s.Cancelled ? "是" : "否");
            kv("推荐组合", S(s.RecommendationText, StRecommend));
            kvs("结果文件", outputFile);
            return sh;
        }

        // ---------------- OOXML 部件 ----------------

        static string BuildContentTypes(int sheetCount)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
            sb.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
            sb.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
            sb.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
            for (int i = 1; i <= sheetCount; i++)
                sb.Append("<Override PartName=\"/xl/worksheets/sheet" + i + ".xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            sb.Append("<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
            sb.Append("</Types>");
            return sb.ToString();
        }

        static string BuildWorkbook(List<Sheet> sheets)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<workbook xmlns=\"" + Ns + "\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
            for (int i = 0; i < sheets.Count; i++)
                sb.Append("<sheet name=\"").Append(Escape(ClampSheetName(sheets[i].Name))).Append("\" sheetId=\"").Append(i + 1).Append("\" r:id=\"rId").Append(i + 1).Append("\"/>");
            sb.Append("</sheets></workbook>");
            return sb.ToString();
        }

        static string BuildWorkbookRels(int sheetCount)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            for (int i = 1; i <= sheetCount; i++)
                sb.Append("<Relationship Id=\"rId").Append(i).Append("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet").Append(i).Append(".xml\"/>");
            sb.Append("<Relationship Id=\"rId").Append(sheetCount + 1).Append("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
            sb.Append("</Relationships>");
            return sb.ToString();
        }

        static string BuildStyles()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<styleSheet xmlns=\"" + Ns + "\">");
            // 字体：0 常规 / 1 表头（白粗）/ 2 推荐结论（深红粗）/ 3 正确（绿粗）/ 4 错误（红）/ 5 弱化（灰）
            sb.Append("<fonts count=\"6\">")
              .Append("<font><sz val=\"10\"/><name val=\"微软雅黑\"/></font>")
              .Append("<font><b/><sz val=\"10\"/><color rgb=\"FFFFFFFF\"/><name val=\"微软雅黑\"/></font>")
              .Append("<font><b/><sz val=\"11\"/><color rgb=\"FFC00000\"/><name val=\"微软雅黑\"/></font>")
              .Append("<font><b/><sz val=\"10\"/><color rgb=\"FF006100\"/><name val=\"微软雅黑\"/></font>")
              .Append("<font><sz val=\"10\"/><color rgb=\"FF9C0006\"/><name val=\"微软雅黑\"/></font>")
              .Append("<font><sz val=\"10\"/><color rgb=\"FF7F7F7F\"/><name val=\"微软雅黑\"/></font>")
              .Append("</fonts>");
            // 填充：0 无 / 1 gray125（规范要求）/ 2 表头深蓝 / 3 推荐行浅绿 / 4 NG 行淡红
            sb.Append("<fills count=\"5\">")
              .Append("<fill><patternFill patternType=\"none\"/></fill>")
              .Append("<fill><patternFill patternType=\"gray125\"/></fill>")
              .Append("<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF1F4E79\"/><bgColor indexed=\"64\"/></patternFill></fill>")
              .Append("<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFE2EFDA\"/><bgColor indexed=\"64\"/></patternFill></fill>")
              .Append("<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFFDE9E9\"/><bgColor indexed=\"64\"/></patternFill></fill>")
              .Append("</fills>");
            sb.Append("<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>");
            sb.Append("<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>");
            sb.Append("<cellXfs count=\"11\">")
              .Append("<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>")                                                                                       // 0
              .Append("<xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\"/></xf>") // 1
              .Append("<xf numFmtId=\"10\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>")                                             // 2
              .Append("<xf numFmtId=\"0\" fontId=\"2\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>")                                                     // 3
              .Append("<xf numFmtId=\"0\" fontId=\"3\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>")                                                     // 4
              .Append("<xf numFmtId=\"0\" fontId=\"4\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>")                                                     // 5
              .Append("<xf numFmtId=\"0\" fontId=\"5\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>")                                                     // 6
              .Append("<xf numFmtId=\"0\" fontId=\"3\" fillId=\"3\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\"/>")                                     // 7
              .Append("<xf numFmtId=\"10\" fontId=\"3\" fillId=\"3\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\" applyFont=\"1\" applyFill=\"1\"/>")            // 8
              .Append("<xf numFmtId=\"0\" fontId=\"0\" fillId=\"4\" borderId=\"0\" xfId=\"0\" applyFill=\"1\"/>")                                                     // 9 NG 行淡红
              .Append("<xf numFmtId=\"0\" fontId=\"4\" fillId=\"4\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\"/>")                                     // 10 NG 行淡红 + 红字
              .Append("</cellXfs>");
            sb.Append("<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>");
            sb.Append("</styleSheet>");
            return sb.ToString();
        }

        static string BuildSheetXml(Sheet sh)
        {
            int rows = Math.Max(1, sh.Rows.Count);
            int cols = Math.Max(1, sh.Widths.Length);
            StringBuilder sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<worksheet xmlns=\"" + Ns + "\">");
            sb.Append("<dimension ref=\"A1:").Append(ColRef(cols)).Append(rows).Append("\"/>");
            sb.Append("<sheetViews><sheetView workbookViewId=\"0\">");
            if (sh.FreezeRows > 0)
            {
                sb.Append("<pane ySplit=\"").Append(sh.FreezeRows).Append("\" topLeftCell=\"A").Append(sh.FreezeRows + 1)
                  .Append("\" activePane=\"bottomLeft\" state=\"frozen\"/>")
                  .Append("<selection pane=\"bottomLeft\" activeCell=\"A").Append(sh.FreezeRows + 1).Append("\" sqref=\"A").Append(sh.FreezeRows + 1).Append("\"/>");
            }
            sb.Append("</sheetView></sheetViews>");
            sb.Append("<sheetFormatPr defaultRowHeight=\"16\"/>");
            if (sh.Widths.Length > 0)
            {
                sb.Append("<cols>");
                for (int i = 0; i < sh.Widths.Length; i++)
                    sb.Append("<col min=\"").Append(i + 1).Append("\" max=\"").Append(i + 1).Append("\" width=\"")
                      .Append(sh.Widths[i].ToString("0.#", CultureInfo.InvariantCulture)).Append("\" customWidth=\"1\"/>");
                sb.Append("</cols>");
            }
            sb.Append("<sheetData>");
            for (int r = 0; r < sh.Rows.Count; r++)
            {
                sb.Append("<row r=\"").Append(r + 1).Append("\">");
                List<Cell> row = sh.Rows[r];
                for (int c = 0; c < row.Count; c++)
                {
                    Cell cell = row[c];
                    sb.Append("<c r=\"").Append(ColRef(c + 1)).Append(r + 1).Append('"');
                    if (cell.Style != StDefault) sb.Append(" s=\"").Append(cell.Style).Append('"');
                    if (cell.Value == null) { sb.Append("/>"); continue; }
                    if (cell.Value is string)
                    {
                        sb.Append(" t=\"inlineStr\"><is><t xml:space=\"preserve\">").Append(Escape(Clean((string)cell.Value))).Append("</t></is></c>");
                    }
                    else
                    {
                        sb.Append("><v>").Append(Num(Convert.ToDouble(cell.Value, CultureInfo.InvariantCulture))).Append("</v></c>");
                    }
                }
                sb.Append("</row>");
            }
            sb.Append("</sheetData>");
            if (!string.IsNullOrEmpty(sh.AutoFilterRef)) sb.Append("<autoFilter ref=\"").Append(sh.AutoFilterRef).Append("\"/>");
            sb.Append("<pageMargins left=\"0.7\" right=\"0.7\" top=\"0.75\" bottom=\"0.75\" header=\"0.3\" footer=\"0.3\"/>");
            sb.Append("</worksheet>");
            return sb.ToString();
        }

        static void AddEntry(ZipArchive zip, string name, string content)
        {
            ZipArchiveEntry e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (StreamWriter w = new StreamWriter(e.Open(), new UTF8Encoding(false)))
            {
                w.Write(content);
            }
        }

        // ---------------- 工具 ----------------

        static string[] s_Letters = { "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M", "N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z" };

        /// <summary>列号（从 1 起）转字母</summary>
        static string ColRef(int col)
        {
            if (col <= 26) return s_Letters[col - 1];
            return s_Letters[(col - 1) / 26 - 1] + s_Letters[(col - 1) % 26];
        }

        /// <summary>去掉 XML 1.0 不允许的控制字符，换行折成空格</summary>
        static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            StringBuilder sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c == '\r' || c == '\n' || c == '\t') sb.Append(' ');
                else if (c < 0x20 || c == 0xFFFE || c == 0xFFFF) continue;
                else sb.Append(c);
            }
            return sb.ToString();
        }

        static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        static string Num(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "0";
            return v.ToString("R", CultureInfo.InvariantCulture);
        }

        static string ClampSheetName(string name)
        {
            foreach (char c in new[] { ':', '\\', '/', '?', '*', '[', ']' }) name = name.Replace(c, '-');
            return name.Length <= 31 ? name : name.Substring(0, 31);
        }
    }
}
