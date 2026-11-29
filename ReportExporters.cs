#pragma warning disable CS0618, CA1416, CA1422

using Android.Content;
using Android.Graphics;
using Android.Graphics.Pdf;
using Android.OS;
using Android.Provider;
using Android.Text;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace HalaqaAttendance;

// ============================================================
// 7. مستورد ملفات إكسل ومحادثات واتساب وقاعدة البيانات
// ============================================================
public static class ExcelImporter
{
    public sealed class PreparedImportPayload
    {
        public bool IsHandledDirectly { get; set; }
        public string DirectMessage { get; set; } = "";
        public bool IsWhatsAppChat { get; set; }
        public List<WhatsAppChatImporter.ExtractedChatCard> WaCards { get; set; } = new();
        public List<UnregisteredCandidate> UnregisteredStudents { get; set; } = new();
    }

    public static PreparedImportPayload AnalyzeUriForImport(Context ctx, AppDatabase db, Android.Net.Uri uri, string fallbackDateIso)
    {
        try
        {
            using var rawStream = ctx.ContentResolver?.OpenInputStream(uri);
            if (rawStream == null)
                return new PreparedImportPayload { IsHandledDirectly = true, DirectMessage = "تعذر قراءة الملف المختار." };

            byte[] headerPeek = new byte[16];
            int peekRead = rawStream.Read(headerPeek, 0, headerPeek.Length);
            if (peekRead < 4)
                return new PreparedImportPayload { IsHandledDirectly = true, DirectMessage = "الملف فارغ." };

            bool isSqlite = peekRead >= 15 && Encoding.ASCII.GetString(headerPeek, 0, 15) == "SQLite format 3";
            bool isZipXlsx = headerPeek[0] == 0x50 && headerPeek[1] == 0x4B;

            if (isSqlite || isZipXlsx)
            {
                using var ms = new MemoryStream();
                ms.Write(headerPeek, 0, peekRead);
                rawStream.CopyTo(ms);
                byte[] allBytes = ms.ToArray();

                if (isSqlite)
                {
                    bool ok = db.RestoreRawDatabaseBytes(allBytes);
                    return new PreparedImportPayload
                    {
                        IsHandledDirectly = true,
                        DirectMessage = ok ? "✅ تم استعادة النسخة الاحتياطية لقاعدة البيانات بالكامل." : "فشلت استعادة قاعدة البيانات."
                    };
                }

                var (_, _, msg) = ImportXlsxOrCsvBytes(ctx, db, uri, allBytes, null, fallbackDateIso);
                return new PreparedImportPayload { IsHandledDirectly = true, DirectMessage = msg };
            }

            using var combined = new MemoryStream();
            combined.Write(headerPeek, 0, peekRead);
            rawStream.CopyTo(combined);
            combined.Position = 0;

            // فحص أول 16 كيلوبايت فقط لمعرفة إن كان ملف محادثة واتساب دون مضاعفة حجم الملف في الذاكرة
            int sampleLen = (int)Math.Min(combined.Length, 16384L);
            byte[] sampleBuf = new byte[sampleLen];
            int sampleRead = combined.Read(sampleBuf, 0, sampleLen);
            string sampleText = Encoding.UTF8.GetString(sampleBuf, 0, sampleRead).TrimStart('﻿');
            combined.Position = 0;

            if (WhatsAppChatImporter.IsWhatsAppChatText(sampleText))
            {
                db.BeginBatchCache();
                try
                {
                    var chatAnalysis = WhatsAppChatImporter.AnalyzeStream(combined, ctx, db);
                    if (!chatAnalysis.Success)
                    {
                        return new PreparedImportPayload
                        {
                            IsHandledDirectly = true,
                            DirectMessage = chatAnalysis.ErrorMessage
                        };
                    }

                    return new PreparedImportPayload
                    {
                        IsHandledDirectly = false,
                        IsWhatsAppChat = true,
                        WaCards = chatAnalysis.Cards,
                        UnregisteredStudents = chatAnalysis.UnregisteredStudents
                    };
                }
                finally
                {
                    db.EndBatchCache();
                }
            }

            string rawText;
            using (var reader = new StreamReader(combined, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                rawText = reader.ReadToEnd();

            var (_, _, csvMsg) = ImportXlsxOrCsvBytes(ctx, db, uri, null, rawText, fallbackDateIso);
            return new PreparedImportPayload { IsHandledDirectly = true, DirectMessage = csvMsg };
        }
        catch (Exception ex)
        {
            return new PreparedImportPayload { IsHandledDirectly = true, DirectMessage = $"حدث خطأ أثناء تحليل الملف: {ex.Message}" };
        }
    }

    public static (int StudentsImported, int RecordsImported, string Message) ImportFromUri(
        Context ctx, AppDatabase db, Android.Net.Uri uri, string fallbackDateIso)
    {
        var analyzed = AnalyzeUriForImport(ctx, db, uri, fallbackDateIso);
        if (analyzed.IsHandledDirectly)
            return (0, 0, analyzed.DirectMessage);

        var (stC, recC, _, msg) = WhatsAppChatImporter.ImportCardsBatch(ctx, db, analyzed.WaCards, new List<UnregisteredCandidate>());
        return (stC, recC, msg);
    }

    private static (int StudentsImported, int RecordsImported, string Message) ImportXlsxOrCsvBytes(
        Context ctx, AppDatabase db, Android.Net.Uri uri, byte[]? xlsxBytes, string? csvText, string fallbackDateIso)
    {
        try
        {
            string fileName = WhatsAppChatImporter.GetDisplayName(ctx, uri);
            var dateMatch = Regex.Match(fileName, @"(20\d{2}-\d{2}-\d{2})");
            string fileDate = dateMatch.Success ? dateMatch.Groups[1].Value : fallbackDateIso;

            List<List<string>> rows = xlsxBytes != null
                ? ReadXlsxFirstSheet(xlsxBytes)
                : ReadCsvRows(csvText ?? "");

            if (rows.Count < 2) return (0, 0, "الملف لا يحتوي على صفوف بيانات كافية.");

            var headers = rows[0].Select(h => h.Trim()).ToList();
            var normHeaders = headers.Select(ArabicHelper.Normalize).ToList();

            int idxName = FindCol(normHeaders, "اسم الطالب", "الاسم", "الطالب", "name");
            int idxPhone = FindCol(normHeaders, "رقم الهاتف", "الهاتف", "الجوال", "الرقم", "phone");
            int idxAddedDate = FindCol(normHeaders, "تاريخ الاضافه", "تاريخ الانضمام", "تاريخ التسجيل", "addeddate", "added date");
            int idxAliases = FindCol(normHeaders, "الاسماء البديله", "اسماء بديله", "aliases");
            int idxStatus = FindCol(normHeaders, "الحاله", "status");
            int idxDate = FindCol(normHeaders, "التاريخ الميلادي", "التاريخ", "date");
            if (idxDate == idxAddedDate) idxDate = -1;
            int idxTime = FindCol(normHeaders, "الوقت", "وقت الارسال", "time");

            if (idxName == -1) return (0, 0, "لم يتم العثور على عمود (اسم الطالب) أو (الاسم) في الملف.");

            var prefs = ctx.GetSharedPreferences("HalaqaPrefs", FileCreationMode.Private);
            int formatStyle = AppDatabase.GetRecitationFormatStyle(prefs);
            int printMode = AppDatabase.GetRecitationPrintMode(prefs);
            string customTemplate = AppDatabase.GetRecitationCustomTemplate(prefs);
            var formattedFields = AppDatabase.GetFormattedQuranFields(prefs);
            var quranFields = AppDatabase.GetQuranFields(prefs);

            int stCount = 0, recCount = 0, addedDatesUpdated = 0;

            var wDb = db.WritableDatabase!;
            wDb.BeginTransaction();
            db.BeginBatchCache();
            try
            {
                for (int r = 1; r < rows.Count; r++)
                {
                    var row = rows[r];
                    string name = idxName < row.Count ? AppDatabase.CleanPersonDisplayName(row[idxName]) : "";
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string phone = (idxPhone >= 0 && idxPhone < row.Count) ? ArabicHelper.CleanPhone(row[idxPhone]) : "";
                    if (db.AddStudent(phone, name)) stCount++;

                    var matchedStudent = db.FindMatchingStudent(ctx, phone, name, allowContactLookup: false);

                    if (matchedStudent != null && idxAddedDate >= 0 && idxAddedDate < row.Count)
                    {
                        string rawAdd = (row[idxAddedDate] ?? "").Trim();
                        if (!string.IsNullOrWhiteSpace(rawAdd) && rawAdd != "-")
                        {
                            var parsedDt = ArabicHelper.TryParseRawDate(rawAdd, DateTime.Now);
                            if (parsedDt.HasValue)
                            {
                                db.UpdateStudentAddedDate(matchedStudent.Id, parsedDt.Value.ToString("yyyy-MM-dd"));
                                addedDatesUpdated++;
                            }
                        }
                    }

                    if (matchedStudent != null && idxAliases >= 0 && idxAliases < row.Count)
                    {
                        string rawAliases = (row[idxAliases] ?? "").Trim();
                        if (!string.IsNullOrWhiteSpace(rawAliases) && rawAliases != "-")
                        {
                            foreach (var al in rawAliases.Split(new[] { '|', '،', ',' }, StringSplitOptions.RemoveEmptyEntries))
                                db.AddStudentAlias(matchedStudent.Id, al.Trim());
                        }
                    }

                    if (idxStatus >= 0)
                    {
                        string status = idxStatus < row.Count ? ArabicHelper.StripDecorations(row[idxStatus]) : "";
                        if (string.IsNullOrWhiteSpace(status) || status == "غائب" || status == "-") continue;

                        string recDate = fileDate;
                        if (idxDate >= 0 && idxDate < row.Count && !string.IsNullOrWhiteSpace(row[idxDate]))
                            recDate = ArabicHelper.ResolveSmartDate(row[idxDate], null, null).GregIso;

                        string recTime = (idxTime >= 0 && idxTime < row.Count && !string.IsNullOrWhiteSpace(row[idxTime]))
                            ? row[idxTime].Trim() : DateTime.Now.ToString("HH:mm");

                        var fields = new Dictionary<string, string> { ["الاسم"] = name };
                        int verses = 0;

                        for (int c = 0; c < headers.Count && c < row.Count; c++)
                        {
                            if (c == idxName || c == idxPhone || c == idxAddedDate || c == idxAliases || c == idxStatus || c == idxDate || c == idxTime) continue;
                            string h = headers[c];
                            string val = ArabicHelper.StripDecorations(row[c]);
                            if (string.IsNullOrWhiteSpace(val) || val == "-" || val == "لم يُحدد") val = "";

                            if (quranFields.Contains(h))
                            {
                                if (!string.IsNullOrEmpty(val))
                                {
                                    var parsed = QuranParser.ParseQuranEntry(val, -1, 0, formatStyle, false, printMode, customTemplate);
                                    if (formattedFields.Contains(h))
                                        val = parsed.FormattedText;
                                    if (h == "التسميع") verses = parsed.VerseCount;
                                }
                            }
                            fields[h] = val;
                        }

                        AppDatabase.ApplyFixedFieldValues(prefs, fields, status);

                        if (status == "حاضر") fields["السبب"] = "";

                        string finalName = matchedStudent != null ? matchedStudent.Name : name;
                        string usePhone = matchedStudent != null && !string.IsNullOrEmpty(matchedStudent.Phone) ? matchedStudent.Phone : phone;
                        string key = AppDatabase.MakeStudentKey(usePhone, finalName);
                        fields["الاسم"] = finalName;

                        db.SaveAttendanceRow(key, usePhone, finalName, status, recDate, ArabicHelper.ToHijriFromIso(recDate), recTime, fields, verses);
                        recCount++;
                    }
                }
                wDb.SetTransactionSuccessful();
            }
            finally
            {
                db.EndBatchCache();
                wDb.EndTransaction();
            }

            foreach (var st in db.GetAllStudents())
                db.RecalculateStudentProgress(st.StudentKey, st.Name);

            string addNote = addedDatesUpdated > 0 ? $"\n• تواريخ إضافة محدّثة: {addedDatesUpdated}" : "";
            return (stCount, recCount, $"✅ تم الاستيراد بنجاح:\n• طلاب تمت إضافتهم/تحديثهم: {stCount}{addNote}\n• سجلات حضور وإنجاز مستوردة: {recCount}");
        }
        catch (Exception ex)
        {
            return (0, 0, $"حدث خطأ أثناء قراءة الملف: {ex.Message}");
        }
    }

    private static int FindCol(List<string> normHeaders, params string[] keys)
    {
        for (int i = 0; i < normHeaders.Count; i++)
            if (keys.Any(k => normHeaders[i] == k || normHeaders[i].Contains(k)))
                return i;
        return -1;
    }

    private static List<List<string>> ReadXlsxFirstSheet(byte[] bytes)
    {
        var result = new List<List<string>>();
        using var ms = new MemoryStream(bytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var sharedStrings = new List<string>();
        var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (ssEntry != null)
        {
            using var sStream = ssEntry.Open();
            var doc = XDocument.Load(sStream);
            XNamespace ns = doc.Root!.Name.Namespace;
            foreach (var si in doc.Descendants(ns + "si"))
                sharedStrings.Add(string.Concat(si.Descendants(ns + "t").Select(t => t.Value)));
        }

        var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml")
                         ?? zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/worksheets/sheet") && e.FullName.EndsWith(".xml"));
        if (sheetEntry == null) return result;

        using var shStream = sheetEntry.Open();
        var shDoc = XDocument.Load(shStream);
        XNamespace sns = shDoc.Root!.Name.Namespace;

        foreach (var rowEl in shDoc.Descendants(sns + "row"))
        {
            var rowCells = new List<string>();
            foreach (var cEl in rowEl.Elements(sns + "c"))
            {
                string cellRef = cEl.Attribute("r")?.Value ?? "";
                int colIdx = ColumnRefToIndex(cellRef);
                while (colIdx >= 0 && rowCells.Count < colIdx) rowCells.Add("");

                string type = cEl.Attribute("t")?.Value ?? "";
                string val = "";

                if (type == "s")
                {
                    if (int.TryParse(cEl.Element(sns + "v")?.Value, out int si) && si >= 0 && si < sharedStrings.Count)
                        val = sharedStrings[si];
                }
                else if (type == "inlineStr")
                    val = string.Concat(cEl.Descendants(sns + "t").Select(t => t.Value));
                else
                    val = cEl.Element(sns + "v")?.Value ?? "";

                rowCells.Add(val);
            }
            if (rowCells.Any(x => !string.IsNullOrWhiteSpace(x)))
                result.Add(rowCells);
        }
        return result;
    }

    private static int ColumnRefToIndex(string cellRef)
    {
        if (string.IsNullOrEmpty(cellRef)) return -1;
        int col = 0;
        foreach (char ch in cellRef)
        {
            if (char.IsLetter(ch)) col = col * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
            else break;
        }
        return col - 1;
    }

    private static List<List<string>> ReadCsvRows(string text)
    {
        var rows = new List<List<string>>();
        string clean = text.TrimStart('\uFEFF');
        foreach (var line in clean.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false;
            foreach (char ch in line)
            {
                if (ch == '"') inQuotes = !inQuotes;
                else if (ch == ',' && !inQuotes) { cols.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(ch);
            }
            cols.Add(sb.ToString());
            rows.Add(cols);
        }
        return rows;
    }
}

// ============================================================
// 8. مولّد ملفات إكسل حقيقية (.xlsx)
// ============================================================
public static class ExcelXlsxExporter
{
    public class SheetData
    {
        public string Name { get; set; } = "الكشف";
        public List<string> Headers { get; set; } = new();
        public List<List<string>> Rows { get; set; } = new();
    }

    public static byte[] BuildWorkbook(List<SheetData> sheets)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "[Content_Types].xml", BuildContentTypes(sheets.Count));
            WriteEntry(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                "</Relationships>");
            WriteEntry(zip, "xl/workbook.xml", BuildWorkbookXml(sheets));
            WriteEntry(zip, "xl/_rels/workbook.xml.rels", BuildWorkbookRels(sheets.Count));
            WriteEntry(zip, "xl/styles.xml", BuildStylesXml());

            for (int i = 0; i < sheets.Count; i++)
                WriteEntry(zip, $"xl/worksheets/sheet{i + 1}.xml", BuildSheetXml(sheets[i]));
        }
        return ms.ToArray();
    }

    private static void WriteEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string XmlEsc(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c < 0x20 && c != '\t' && c != '\n' && c != '\r') continue;
            sb.Append(c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", '\'' => "&apos;", _ => c.ToString() });
        }
        return sb.ToString();
    }

    private static string ColLetter(int index)
    {
        string col = "";
        int n = index + 1;
        while (n > 0) { int rem = (n - 1) % 26; col = (char)('A' + rem) + col; n = (n - 1) / 26; }
        return col;
    }

    private static string BuildContentTypes(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
        sb.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
        sb.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
        sb.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
        sb.Append("<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
        for (int i = 1; i <= sheetCount; i++)
            sb.Append($"<Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        sb.Append("</Types>");
        return sb.ToString();
    }

    private static string BuildWorkbookXml(List<SheetData> sheets)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
        for (int i = 0; i < sheets.Count; i++)
        {
            string safeName = XmlEsc(sheets[i].Name.Length > 30 ? sheets[i].Name.Substring(0, 30) : sheets[i].Name);
            sb.Append($"<sheet name=\"{safeName}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>");
        }
        sb.Append("</sheets></workbook>");
        return sb.ToString();
    }

    private static string BuildWorkbookRels(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        for (int i = 1; i <= sheetCount; i++)
            sb.Append($"<Relationship Id=\"rId{i}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i}.xml\"/>");
        sb.Append($"<Relationship Id=\"rId{sheetCount + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
        sb.Append("</Relationships>");
        return sb.ToString();
    }

    private static string BuildStylesXml() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
        "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
        "<fonts count=\"2\">" +
        "  <font><sz val=\"11\"/><name val=\"Arial\"/></font>" +
        "  <font><b/><sz val=\"11\"/><color rgb=\"FFFFFFFF\"/><name val=\"Arial\"/></font>" +
        "</fonts>" +
        "<fills count=\"4\">" +
        "  <fill><patternFill patternType=\"none\"/></fill>" +
        "  <fill><patternFill patternType=\"gray125\"/></fill>" +
        "  <fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF1B5E20\"/></patternFill></fill>" +
        "  <fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFF1F8E9\"/></patternFill></fill>" +
        "</fills>" +
        "<borders count=\"2\">" +
        "  <border><left/><right/><top/><bottom/><diagonal/></border>" +
        "  <border>" +
        "    <left style=\"thin\"><color rgb=\"FFBDBDBD\"/></left>" +
        "    <right style=\"thin\"><color rgb=\"FFBDBDBD\"/></right>" +
        "    <top style=\"thin\"><color rgb=\"FFBDBDBD\"/></top>" +
        "    <bottom style=\"thin\"><color rgb=\"FFBDBDBD\"/></bottom>" +
        "  </border>" +
        "</borders>" +
        "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
        "<cellXfs count=\"4\">" +
        "  <xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
        "  <xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"1\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>" +
        "  <xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"right\" vertical=\"center\" wrapText=\"1\"/></xf>" +
        "  <xf numFmtId=\"0\" fontId=\"0\" fillId=\"3\" borderId=\"1\" xfId=\"0\" applyFill=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"right\" vertical=\"center\" wrapText=\"1\"/></xf>" +
        "</cellXfs>" +
        "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>" +
        "</styleSheet>";

    private static string BuildSheetXml(SheetData sheet)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
        sb.Append("<sheetViews><sheetView workbookViewId=\"0\" rightToLeft=\"1\"/></sheetViews><cols>");
        for (int c = 0; c < sheet.Headers.Count; c++)
            sb.Append($"<col min=\"{c + 1}\" max=\"{c + 1}\" width=\"{(c <= 2 ? 18 : 23)}\" customWidth=\"1\"/>");
        sb.Append("</cols><sheetData><row r=\"1\" ht=\"26\" customHeight=\"1\">");
        for (int c = 0; c < sheet.Headers.Count; c++)
            sb.Append($"<c r=\"{ColLetter(c)}1\" t=\"inlineStr\" s=\"1\"><is><t>{XmlEsc(sheet.Headers[c])}</t></is></c>");
        sb.Append("</row>");

        for (int r = 0; r < sheet.Rows.Count; r++)
        {
            int rowNum = r + 2;
            int styleId = (r % 2 == 1) ? 3 : 2;
            sb.Append($"<row r=\"{rowNum}\">");
            var row = sheet.Rows[r];
            for (int c = 0; c < sheet.Headers.Count; c++)
                sb.Append($"<c r=\"{ColLetter(c)}{rowNum}\" t=\"inlineStr\" s=\"{styleId}\"><is><t>{XmlEsc(c < row.Count ? row[c] : "")}</t></is></c>");
            sb.Append("</row>");
        }
        sb.Append("</sheetData></worksheet>");
        return sb.ToString();
    }
}

// ============================================================
// 9. مولّد تقارير PDF بجداول عربية RTL + أداة الحفظ والمشاركة + التقرير الفردي
// ============================================================
public static class PdfTableExporter
{
    public static byte[] BuildTablePdf(
        string title,
        string subTitle,
        List<string> headers,
        List<List<string>> rows,
        string summaryBannerText = "")
    {
        const int pageW = 842, pageH = 595, margin = 24;
        int tableW = pageW - (margin * 2);

        using var doc = new PdfDocument();
        var bgHeader = new Paint { Color = Color.ParseColor("#1B5E20") };
        var bgAlt = new Paint { Color = Color.ParseColor("#F4F8F4") };
        var bgPresent = new Paint { Color = Color.ParseColor("#E8F5E9") };
        var bgExcused = new Paint { Color = Color.ParseColor("#FFF8E1") };
        var bgAbsent = new Paint { Color = Color.ParseColor("#FFEBEE") };
        var bgBanner = new Paint { Color = Color.ParseColor("#EDF7ED") };
        var borderPaint = new Paint { Color = Color.ParseColor("#B0BEC5"), StrokeWidth = 0.8f };
        borderPaint.SetStyle(Paint.Style.Stroke);
        var bannerBorder = new Paint { Color = Color.ParseColor("#81C784"), StrokeWidth = 1.0f };
        bannerBorder.SetStyle(Paint.Style.Stroke);

        var titlePaint = new TextPaint { Color = Color.ParseColor("#1B5E20"), TextSize = 16f, AntiAlias = true };
        titlePaint.SetTypeface(Typeface.Create(Typeface.Default, TypefaceStyle.Bold));
        var subPaint = new TextPaint { Color = Color.ParseColor("#455A64"), TextSize = 11f, AntiAlias = true };
        var bannerPaint = new TextPaint { Color = Color.ParseColor("#1B5E20"), TextSize = 9.5f, AntiAlias = true };
        bannerPaint.SetTypeface(Typeface.Create(Typeface.Default, TypefaceStyle.Bold));
        var headerTextPaint = new TextPaint { Color = Color.White, TextSize = 9.5f, AntiAlias = true };
        headerTextPaint.SetTypeface(Typeface.Create(Typeface.Default, TypefaceStyle.Bold));
        var cellTextPaint = new TextPaint { Color = Color.ParseColor("#212121"), TextSize = 9f, AntiAlias = true };

        float[] colWidths = ComputeColumnWidths(headers, tableW);
        int pageNum = 1;
        PdfDocument.Page page = doc.StartPage(new PdfDocument.PageInfo.Builder(pageW, pageH, pageNum).Create());
        Canvas canvas = page.Canvas!;
        float y = DrawPageTop(canvas, title, subTitle, titlePaint, subPaint, pageW, margin);

        if (pageNum == 1 && !string.IsNullOrWhiteSpace(summaryBannerText))
            y = DrawSummaryBanner(canvas, summaryBannerText, y, margin, tableW, bannerPaint, bgBanner, bannerBorder);

        y = DrawTableRow(canvas, headers, colWidths, y, margin, tableW, headerTextPaint, bgHeader, borderPaint, true, null);

        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            if (y + MeasureRowHeight(row, colWidths, cellTextPaint) > pageH - margin)
            {
                doc.FinishPage(page);
                pageNum++;
                page = doc.StartPage(new PdfDocument.PageInfo.Builder(pageW, pageH, pageNum).Create());
                canvas = page.Canvas!;
                y = DrawPageTop(canvas, title, $"{subTitle} - صفحة {pageNum}", titlePaint, subPaint, pageW, margin);
                y = DrawTableRow(canvas, headers, colWidths, y, margin, tableW, headerTextPaint, bgHeader, borderPaint, true, null);
            }

            Paint? rowBg = (r % 2 == 1) ? bgAlt : null;
            y = DrawTableRow(canvas, row, colWidths, y, margin, tableW, cellTextPaint, rowBg, borderPaint, false,
                val => val == "حاضر" ? bgPresent : val == "غائب بعذر" ? bgExcused : val == "غائب" ? bgAbsent : null);
        }

        doc.FinishPage(page);
        using var ms = new MemoryStream();
        doc.WriteTo(ms);
        return ms.ToArray();
    }

    private static float DrawSummaryBanner(Canvas canvas, string bannerText, float y, int margin, int tableW,
        TextPaint paint, Paint bg, Paint border)
    {
        var sl = CreateLayout(bannerText, paint, tableW - 14);
        float boxH = Math.Max(28f, sl.Height + 12f);
        canvas.DrawRect(margin, y, margin + tableW, y + boxH, bg);
        canvas.DrawRect(margin, y, margin + tableW, y + boxH, border);
        canvas.Save();
        canvas.Translate(margin + 7, y + (boxH - sl.Height) / 2f);
        sl.Draw(canvas);
        canvas.Restore();
        return y + boxH + 8f;
    }

    private static float[] ComputeColumnWidths(List<string> headers, int totalW)
    {
        float[] weights = new float[headers.Count];
        float sum = 0;
        for (int i = 0; i < headers.Count; i++)
        {
            string h = headers[i];
            float w = h.Contains("الاسم") || h.Contains("اسم") ? 1.5f
                    : h.Contains("التسميع") || h.Contains("المراجعة") ? 1.4f
                    : h.Contains("الحالة") || h.Contains("وقت") || h.Contains("النسبة") || h.Contains("الآيات") ? 0.7f : 1.0f;
            weights[i] = w; sum += w;
        }
        float[] widths = new float[headers.Count];
        for (int i = 0; i < headers.Count; i++) widths[i] = (weights[i] / sum) * totalW;
        return widths;
    }

    private static float DrawPageTop(Canvas canvas, string title, string sub, TextPaint tp, TextPaint sp, int pageW, int margin)
    {
        DrawRtlTextBox(canvas, title, margin, margin, pageW - margin * 2, tp);
        DrawRtlTextBox(canvas, sub, margin, margin + 22, pageW - margin * 2, sp);
        return margin + 44;
    }

    private static StaticLayout CreateLayout(string text, TextPaint paint, int width)
    {
        var jStr = new Java.Lang.String(text ?? "");
        return StaticLayout.Builder.Obtain(jStr, 0, jStr.Length(), paint, Math.Max(16, width))
            .SetAlignment(Android.Text.Layout.Alignment.AlignCenter)
            .SetLineSpacing(0f, 1.05f)
            .SetIncludePad(true)
            .SetTextDirection(TextDirectionHeuristics.Rtl!)
            .Build();
    }

    private static void DrawRtlTextBox(Canvas canvas, string text, float x, float y, int width, TextPaint paint)
    {
        var sl = CreateLayout(text, paint, width);
        canvas.Save(); canvas.Translate(x, y); sl.Draw(canvas); canvas.Restore();
    }

    private static float MeasureRowHeight(List<string> cells, float[] colWidths, TextPaint paint)
    {
        float maxH = 22f;
        for (int i = 0; i < colWidths.Length; i++)
        {
            var sl = CreateLayout(i < cells.Count ? cells[i] : "", paint, (int)colWidths[i] - 6);
            if (sl.Height + 10 > maxH) maxH = sl.Height + 10;
        }
        return maxH;
    }

    private static float DrawTableRow(Canvas canvas, List<string> cells, float[] colWidths, float y, int margin, int tableW,
        TextPaint paint, Paint? rowBg, Paint border, bool isHeader, Func<string, Paint?>? cellBgSelector)
    {
        float rowH = MeasureRowHeight(cells, colWidths, paint);
        if (isHeader && rowH < 26f) rowH = 26f;
        float rightEdge = margin + tableW;

        for (int i = 0; i < colWidths.Length; i++)
        {
            float w = colWidths[i];
            float left = rightEdge - w;
            string txt = i < cells.Count ? cells[i] : "";

            Paint? bg = cellBgSelector?.Invoke(txt) ?? rowBg;
            if (bg != null) canvas.DrawRect(left, y, rightEdge, y + rowH, bg);
            canvas.DrawRect(left, y, rightEdge, y + rowH, border);

            var sl = CreateLayout(txt, paint, (int)w - 6);
            canvas.Save();
            canvas.Translate(left + 3, y + (rowH - sl.Height) / 2f);
            sl.Draw(canvas);
            canvas.Restore();
            rightEdge = left;
        }
        return y + rowH;
    }
}

public static class FileExportHelper
{
    public static (Android.Net.Uri? FileUri, string DisplayPath) SaveToDownloads(Context ctx, string fileName, string mimeType, byte[] data)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
        {
            var values = new ContentValues();
            values.Put("_display_name", fileName);
            values.Put("mime_type", mimeType);
            values.Put("relative_path", "Download/HalaqaReports");

            var uri = ctx.ContentResolver?.Insert(MediaStore.Downloads.ExternalContentUri!, values);
            if (uri != null)
            {
                using var stream = ctx.ContentResolver?.OpenOutputStream(uri);
                stream?.Write(data, 0, data.Length);
                return (uri, $"التنزيلات / HalaqaReports / {fileName}");
            }
        }

        string dir = System.IO.Path.Combine(
            Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryDownloads)!.AbsolutePath,
            "HalaqaReports");
        Directory.CreateDirectory(dir);
        string fullPath = System.IO.Path.Combine(dir, fileName);
        File.WriteAllBytes(fullPath, data);
        return (null, fullPath);
    }

    public static void ShareFile(Context ctx, Android.Net.Uri? uri, string mimeType, string chooserTitle)
    {
        if (uri == null) return;
        try
        {
            var intent = new Intent(Intent.ActionSend);
            intent.SetType(mimeType);
            intent.PutExtra(Intent.ExtraStream, uri);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            ctx.StartActivity(Intent.CreateChooser(intent, chooserTitle));
        }
        catch { }
    }
}

// ============================================================
// 10. منشئ التقارير الفردية الشاملة (نصياً و PDF)
// ============================================================
public static class IndividualStudentReportBuilder
{
    public sealed class PeriodSummary
    {
        public List<string> ActiveDates { get; set; } = new();
        public int PresentCount { get; set; }
        public int ExcusedCount { get; set; }
        public int AbsentCount { get; set; }
        public int AttendanceRate { get; set; }
        public int UniqueVerses { get; set; }
        public string FirstTasmee { get; set; } = "-";
        public string LastTasmee { get; set; } = "-";
        public List<(string DateIso, string DayName, string Status, AttendanceRecord? Record)> Timeline { get; set; } = new();
    }

    private static string NormalizeReportStatus(string? rawStatus)
    {
        string s = (rawStatus ?? "").Trim();
        if (s == "حاضر") return "حاضر";
        if (s == "مستأذن" || s == "غائب بعذر") return "غائب بعذر";
        return "غائب";
    }

    private static string CleanTajweedWithoutSheikh(string? rawTajweed)
    {
        if (string.IsNullOrWhiteSpace(rawTajweed) || rawTajweed == "لم يُحدد") return "";
        string cleaned = Regex.Replace(
            rawTajweed,
            @"(?:^|[،,|]\s*|\s+)(?:اسم\s+)?شيخ\s+الحلق[ةه]\s*[:：\-]?\s*.+$",
            "",
            RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"^[\s،,|؛\-]+|[\s،,|؛\-]+$", "").Trim();
        return cleaned;
    }

    private static string BuildCombinedTalqeenAndTajweed(AttendanceRecord rec)
    {
        rec.Fields.TryGetValue("التلقين", out var talRaw);
        rec.Fields.TryGetValue("التجويد", out var tajRaw);

        string tal = (!string.IsNullOrWhiteSpace(talRaw) && talRaw != "لم يُحدد") ? talRaw.Trim() : "";
        string taj = CleanTajweedWithoutSheikh(tajRaw);

        var parts = new List<string>();
        if (!string.IsNullOrEmpty(tal)) parts.Add($"تلقين: {tal}");
        if (!string.IsNullOrEmpty(taj)) parts.Add($"تجويد: {taj}");
        return string.Join(" | ", parts);
    }

    public static PeriodSummary BuildPeriodSummary(
        AppDatabase db,
        ISharedPreferences prefs,
        StudentRecord st,
        string startIso,
        string endIso)
    {
        var offDays = AppDatabase.GetOffDays(prefs);
        var activeDates = db.GetActiveDatesInRange(startIso, endIso, offDays, prefs);

        int absenceMode = AppDatabase.GetAbsenceStartMode(prefs);
        if (absenceMode > 0)
        {
            string firstDate = db.GetStudentFirstAttendanceDate(st);
            string effStart = AppDatabase.ResolveStudentEffectiveStartDate(st, firstDate, absenceMode);
            if (!string.IsNullOrEmpty(effStart))
                activeDates = activeDates.Where(d => string.CompareOrdinal(d, effStart) >= 0).ToList();
        }

        var records = db.GetStudentAttendanceInRange(st, startIso, endIso)
            .OrderBy(r => r.RecordDate)
            .ToList();

        var recByDate = new Dictionary<string, AttendanceRecord>();
        foreach (var r in records)
        {
            if (!recByDate.ContainsKey(r.RecordDate))
                recByDate[r.RecordDate] = r;
        }

        var timelineDates = new List<string>(activeDates);
        var seenDates = new HashSet<string>(activeDates);
        foreach (var r in records)
        {
            if (!string.IsNullOrWhiteSpace(r.RecordDate) &&
                !AppDatabase.IsOffDay(r.RecordDate, offDays, prefs) &&
                seenDates.Add(r.RecordDate))
            {
                timelineDates.Add(r.RecordDate);
            }
        }
        timelineDates.Sort(StringComparer.Ordinal);

        int formatStyle = AppDatabase.GetRecitationFormatStyle(prefs);
        int printMode = AppDatabase.GetRecitationPrintMode(prefs);
        string customTemplate = AppDatabase.GetRecitationCustomTemplate(prefs);

        int present = 0;
        int excused = 0;
        int absent = 0;
        string rawFirstTasmee = "";
        string rawLastTasmee = "";

        var timeline = new List<(string DateIso, string DayName, string Status, AttendanceRecord? Record)>();

        foreach (var d in timelineDates)
        {
            string dayName = DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                ? ArabicHelper.GetArabicDayName(dt)
                : "";

            if (recByDate.TryGetValue(d, out var rec))
            {
                string normStatus = NormalizeReportStatus(rec.Status);
                if (normStatus == "حاضر")
                {
                    present++;
                    if (rec.Fields.TryGetValue("التسميع", out var tasVal) &&
                        !string.IsNullOrWhiteSpace(tasVal) &&
                        tasVal != "لم يُحدد")
                    {
                        string cleanTas = tasVal.Trim();
                        if (string.IsNullOrEmpty(rawFirstTasmee)) rawFirstTasmee = cleanTas;
                        rawLastTasmee = cleanTas;
                    }
                }
                else if (normStatus == "غائب بعذر")
                {
                    excused++;
                }
                else
                {
                    absent++;
                }

                timeline.Add((d, dayName, normStatus, rec));
            }
            else
            {
                absent++;
                timeline.Add((d, dayName, "غائب", null));
            }
        }

        string firstTasmee = QuranParser.ExtractBoundaryRecitation(rawFirstTasmee, wantLast: false, formatStyle, printMode, customTemplate);
        string lastTasmee = QuranParser.ExtractBoundaryRecitation(rawLastTasmee, wantLast: true, formatStyle, printMode, customTemplate);

        int totalDays = timelineDates.Count;
        int rate = totalDays > 0 ? (int)Math.Round(present * 100.0 / totalDays) : 0;
        int uniqueVerses = AppDatabase.ComputeUniqueVersesForRecords(records);

        return new PeriodSummary
        {
            ActiveDates = timelineDates,
            PresentCount = present,
            ExcusedCount = excused,
            AbsentCount = absent,
            AttendanceRate = rate,
            UniqueVerses = uniqueVerses,
            FirstTasmee = firstTasmee,
            LastTasmee = lastTasmee,
            Timeline = timeline
        };
    }

    public static string BuildTextReport(
        AppDatabase db,
        ISharedPreferences prefs,
        StudentRecord st,
        string startIso,
        string endIso)
    {
        var sum = BuildPeriodSummary(db, prefs, st, startIso, endIso);
        string hStart = ArabicHelper.ToHijriFromIso(startIso);
        string hEnd = ArabicHelper.ToHijriFromIso(endIso);

        var sb = new StringBuilder();
        sb.AppendLine("📋 *تقرير متابعة فردي مفصّل للطالب*");
        sb.AppendLine($"👤 الطالب: *{st.Name}*");
        sb.AppendLine($"📅 الفترة: من *{hStart}* ({startIso}) إلى *{hEnd}* ({endIso})");
        sb.AppendLine($"📌 أيام الحلقة الفعلية: *{sum.Timeline.Count}* يوم");
        sb.AppendLine("•┈┈┈┈• 🔏 ♾️ 🔏 •┈┈┈┈•\n");

        sb.AppendLine("📊 *ملخص الفترة:*");
        sb.AppendLine($"• ✅ حاضر: *{sum.PresentCount}* يوم");
        sb.AppendLine($"• ❌ غائب: *{sum.AbsentCount}* يوم");
        sb.AppendLine($"• 🟡 غائب بعذر: *{sum.ExcusedCount}* يوم");
        if (sum.Timeline.Count > 0)
            sb.AppendLine($"• 📈 نسبة الحضور: *{sum.AttendanceRate}%*");
        sb.AppendLine($"• 📖 مجموع الآيات الفريدة المسمّعة: *{sum.UniqueVerses}* آية");
        sb.AppendLine($"• ▶ بداية التسميع: {sum.FirstTasmee}");
        sb.AppendLine($"• ⏹ نهاية التسميع: {sum.LastTasmee}");

        sb.AppendLine("\n🗓️ *السجل التفصيلي للأيام:*");
        if (sum.Timeline.Count == 0)
        {
            sb.AppendLine("لا توجد أيام حلقة مسجّلة في هذه الفترة.");
        }
        else
        {
            int idx = 0;
            foreach (var item in sum.Timeline)
            {
                idx++;
                string icon = item.Status == "حاضر" ? "✅" : item.Status == "غائب بعذر" ? "🟡" : "❌";
                sb.AppendLine($"{idx}. *{item.DateIso}* ({item.DayName}) — {icon} *{item.Status}*");

                if (item.Status == "حاضر" && item.Record != null)
                {
                    string[] detailKeys = { "التلقين", "التسميع", "المراجعة الفردية", "المراجعة الجماعية", "التجويد" };
                    foreach (var dk in detailKeys)
                    {
                        if (item.Record.Fields.TryGetValue(dk, out var dv) && !string.IsNullOrWhiteSpace(dv) && dv != "لم يُحدد")
                        {
                            string cleanVal = dk == "التجويد" ? CleanTajweedWithoutSheikh(dv) : dv.Trim();
                            if (!string.IsNullOrWhiteSpace(cleanVal))
                                sb.AppendLine($"   ▫ {dk}: {cleanVal}");
                        }
                    }
                }
                else if (item.Record != null &&
                         item.Record.Fields.TryGetValue("السبب", out var rsn) &&
                         !string.IsNullOrWhiteSpace(rsn) &&
                         rsn != "لم يُحدد")
                {
                    sb.AppendLine($"   ▫ السبب: {rsn.Trim()}");
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static (Android.Net.Uri? FileUri, string DisplayPath) ExportPdfReport(
        Context ctx,
        AppDatabase db,
        ISharedPreferences prefs,
        StudentRecord st,
        string startIso,
        string endIso)
    {
        var sum = BuildPeriodSummary(db, prefs, st, startIso, endIso);
        string hStart = ArabicHelper.ToHijriFromIso(startIso);
        string hEnd = ArabicHelper.ToHijriFromIso(endIso);

        string summaryBanner =
            $"أيام الحلقة: {sum.Timeline.Count}  |  حاضر: {sum.PresentCount}  |  غائب: {sum.AbsentCount}  |  غائب بعذر: {sum.ExcusedCount}  |  النسبة: {sum.AttendanceRate}%\n" +
            $"مجموع الآيات الفريدة: {sum.UniqueVerses} آية  |  بداية التسميع: {sum.FirstTasmee}  |  نهاية التسميع: {sum.LastTasmee}";

        var headers = new List<string>
        {
            "التاريخ", "اليوم", "الحالة", "التسميع", "المراجعة الفردية", "المراجعة الجماعية", "التلقين / التجويد", "السبب / ملاحظات"
        };

        var rows = new List<List<string>>();
        foreach (var item in sum.Timeline)
        {
            string tas = "";
            string indiv = "";
            string grp = "";
            string talTaj = "";
            string notes = "";

            if (item.Status == "حاضر" && item.Record != null)
            {
                item.Record.Fields.TryGetValue("التسميع", out var t);
                item.Record.Fields.TryGetValue("المراجعة الفردية", out var ir);
                item.Record.Fields.TryGetValue("المراجعة الجماعية", out var gr);

                tas = (!string.IsNullOrWhiteSpace(t) && t != "لم يُحدد") ? t.Trim() : "";
                indiv = (!string.IsNullOrWhiteSpace(ir) && ir != "لم يُحدد") ? ir.Trim() : "";
                grp = (!string.IsNullOrWhiteSpace(gr) && gr != "لم يُحدد") ? gr.Trim() : "";
                talTaj = BuildCombinedTalqeenAndTajweed(item.Record);
            }
            else if (item.Record != null &&
                     item.Record.Fields.TryGetValue("السبب", out var rs) &&
                     !string.IsNullOrWhiteSpace(rs) &&
                     rs != "لم يُحدد")
            {
                notes = rs.Trim();
            }

            rows.Add(new List<string>
            {
                item.DateIso,
                item.DayName,
                item.Status,
                tas,
                indiv,
                grp,
                talTaj,
                notes
            });
        }

        byte[] pdfBytes = PdfTableExporter.BuildTablePdf(
            $"تقرير متابعة فردي مفصّل: {st.Name}",
            $"من: {hStart} ({startIso}) إلى: {hEnd} ({endIso})",
            headers,
            rows,
            summaryBanner);

        string safeName = string.Concat(st.Name.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_'));
        string fileName = $"Halaqa_Student_{safeName}_{startIso}_to_{endIso}.pdf";
        return FileExportHelper.SaveToDownloads(ctx, fileName, "application/pdf", pdfBytes);
    }
}
