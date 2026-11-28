#pragma warning disable CS0618, CA1416, CA1422

using Android.Content;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HalaqaAttendance;

// ============================================================
// مستورد محادثات واتساب المستقل والموسّع (قراءة متدفقة + ترتيب زمني + ربط دقيق)
// ============================================================
public static class WhatsAppChatImporter
{
    public sealed class ExtractedChatCard
    {
        public string Sender { get; set; } = "";
        public string CardText { get; set; } = "";
        public DateTime? Timestamp { get; set; }
        public int SequenceOrder { get; set; }
    }

    public sealed class ChatImportAnalysis
    {
        public bool Success { get; set; }
        public string ErrorMessage { get; set; } = "";
        public int TotalParsedLines { get; set; }
        public int FilteredSystemMessages { get; set; }
        public List<ExtractedChatCard> Cards { get; set; } = new();
        public List<UnregisteredCandidate> UnregisteredStudents { get; set; } = new();
    }

    // أنماط ترويسات رسائل واتساب (عربية وإنجليزية، 12/24 ساعة، مع أو بدون أقواس مربعة)
    private static readonly Regex WaLineHeaderRegex = new(
        @"^\[?(\d{1,4}[/\-\.]\d{1,2}(?:[/\-\.]\d{1,4})?)[,،\s]+(\d{1,2}:\d{2})(?::\d{2})?(?:\s*([صمصباحمساءAPMapm\.]+))?\]?\s*[-–]?\s*([^:\r\n]{1,70}):\s*(.*)$",
        RegexOptions.Compiled);

    private static readonly Regex WaSystemDateLineRegex = new(
        @"^\[?(\d{1,4}[/\-\.]\d{1,2}(?:[/\-\.]\d{1,4})?)[,،\s]+(\d{1,2}:\d{2})(?::\d{2})?(?:\s*([صمصباحمساءAPMapm\.]+))?\]?\s*[-–]?\s*(.+)$",
        RegexOptions.Compiled);

    private static readonly string[] SystemNoisePhrases =
    {
        "الرسائل والمكالمات مشفرة تماما",
        "الرسائل والمكالمات مشفرة",
        "انضم إلى المجموعة",
        "انضم للمجموعة",
        "انضمت إلى المجموعة",
        "انضمت للمجموعة",
        "غادر المجموعة",
        "غادرت المجموعة",
        "أنشأ مجموعة",
        "انشا مجموعة",
        "أضافك",
        "أضاف ",
        "اضاف ",
        "تمت إضافة",
        "أزال ",
        "ازال ",
        "ثبّتت جهة الاتصال",
        "ثبتت جهة الاتصال",
        "غيّر أيقونة",
        "غير أيقونة",
        "غير رمز المجموعة",
        "غير اسم المجموعة",
        "غيّر وصف المجموعة",
        "غير وصف المجموعة",
        "غير الوصف",
        "تم حذف هذه الرسالة",
        "هذه الرسالة تم حذفها",
        "لقد حذفت أنت هذه الرسالة",
        "لقد حذفت انت هذه الرسالة",
        "تم استبعاد الوسائط",
        "لم يتم تضمين الوسائط",
        "الوسائط غير مدرجة",
        "الملف مرفق",
        "مكالمة صوتية فائتة",
        "مكالمة فيديو فائتة",
        "messages and calls are end-to-end encrypted",
        "added ",
        "left the group",
        "joined using this group's invite link",
        "changed the subject",
        "changed this group's icon",
        "media omitted",
        "this message was deleted",
        "you deleted this message"
    };

    public static bool IsWhatsAppChatText(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        int headerHits = 0;
        int checkedLines = 0;

        using var reader = new StringReader(rawText);
        string? line;
        while ((line = reader.ReadLine()) != null && checkedLines < 120)
        {
            checkedLines++;
            string clean = CleanControlAndDigits(line);
            if (WaLineHeaderRegex.IsMatch(clean))
            {
                headerHits++;
                if (headerHits >= 2) return true;
            }
        }

        return headerHits >= 1 && CardParser.SplitMultipleMessages(rawText).Count > 0;
    }

    public static ChatImportAnalysis AnalyzeStream(Stream stream, Context ctx, AppDatabase db)
    {
        var analysis = new ChatImportAnalysis();
        if (stream == null || !stream.CanRead)
        {
            analysis.ErrorMessage = "تعذر فتح مجرى قراءة ملف المحادثة.";
            return analysis;
        }

        var chunks = new List<(string Sender, DateTime? Ts, StringBuilder Body, int Seq)>();
        bool foundAnyHeader = false;
        int seqCounter = 0;

        using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384))
        {
            string? rawLine;
            while ((rawLine = reader.ReadLine()) != null)
            {
                analysis.TotalParsedLines++;
                string cleanLine = CleanControlAndDigits(rawLine);

                var mMsg = WaLineHeaderRegex.Match(cleanLine);
                if (mMsg.Success)
                {
                    foundAnyHeader = true;
                    string sender = mMsg.Groups[4].Value.Trim();
                    string firstLineBody = StripEditedTag(mMsg.Groups[5].Value);

                    if (IsSystemEventSender(sender) || IsSystemNoiseText(firstLineBody))
                    {
                        analysis.FilteredSystemMessages++;
                        continue;
                    }

                    DateTime? ts = CardParser.ParseWhatsAppHeaderTimestamp(
                        mMsg.Groups[1].Value,
                        mMsg.Groups[2].Value,
                        mMsg.Groups[3].Value);

                    var sb = new StringBuilder();
                    if (!string.IsNullOrWhiteSpace(firstLineBody))
                        sb.AppendLine(firstLineBody);

                    chunks.Add((sender, ts, sb, seqCounter++));
                    continue;
                }

                if (foundAnyHeader && WaSystemDateLineRegex.IsMatch(cleanLine))
                {
                    analysis.FilteredSystemMessages++;
                    continue;
                }

                if (foundAnyHeader && chunks.Count > 0)
                {
                    string cleanedBodyLine = StripEditedTag(rawLine);
                    if (IsSystemNoiseText(cleanedBodyLine) || CardParser.IsReactionNotification(cleanedBodyLine))
                    {
                        analysis.FilteredSystemMessages++;
                        continue;
                    }
                    chunks[^1].Body.AppendLine(cleanedBodyLine);
                }
            }
        }

        var extractedCards = new List<ExtractedChatCard>();

        if (foundAnyHeader && chunks.Count > 0)
        {
            foreach (var ch in chunks)
            {
                string body = StripEditedTag(ch.Body.ToString()).Trim();
                if (string.IsNullOrWhiteSpace(body)) continue;

                var subCards = CardParser.SplitMultipleMessages(body);
                if (subCards.Count > 1)
                {
                    foreach (var sc in subCards)
                    {
                        extractedCards.Add(new ExtractedChatCard
                        {
                            Sender = string.IsNullOrWhiteSpace(sc.Sender) ? ch.Sender : sc.Sender,
                            CardText = sc.CardText,
                            Timestamp = sc.Timestamp ?? ch.Ts,
                            SequenceOrder = ch.Seq
                        });
                    }
                }
                else if (CardParser.DetectCardType(body) != null)
                {
                    extractedCards.Add(new ExtractedChatCard
                    {
                        Sender = ch.Sender,
                        CardText = body,
                        Timestamp = ch.Ts,
                        SequenceOrder = ch.Seq
                    });
                }
            }
        }

        // ترتيب البطاقات تصاعدياً من الأقدم إلى الأحدث للحفاظ على تسلسل التسميع الصحيح
        analysis.Cards = extractedCards
            .OrderBy(c => c.Timestamp ?? DateTime.MaxValue)
            .ThenBy(c => c.SequenceOrder)
            .ToList();

        analysis.UnregisteredStudents = CollectUnregisteredCandidates(ctx, db, analysis.Cards);
        analysis.Success = analysis.Cards.Count > 0;
        if (!analysis.Success)
            analysis.ErrorMessage = "لم يتم العثور على بطاقات حضور أو استئذان صالحة داخل ملف المحادثة.";

        return analysis;
    }

    private static List<UnregisteredCandidate> CollectUnregisteredCandidates(
        Context ctx, AppDatabase db, List<ExtractedChatCard> cards)
    {
        var knownStudents = db.GetAllStudents();
        var knownCompactNames = new HashSet<string>();
        foreach (var st in knownStudents)
        {
            foreach (var kn in st.GetAllKnownNames())
            {
                string comp = AppDatabase.NormalizePersonCompact(kn);
                if (!string.IsNullOrEmpty(comp)) knownCompactNames.Add(comp);
            }
        }

        var prefs = ctx.GetSharedPreferences("HalaqaPrefs", FileCreationMode.Private);
        bool allowFuzzyHeaders = prefs?.GetBoolean("DevFuzzyHeaders", false) ?? false;
        var dynFields = db.GetDynamicFields();

        var unregMap = new Dictionary<string, UnregisteredCandidate>();

        foreach (var card in cards)
        {
            try
            {
                var ext = CardParser.ParseMessage(card.CardText, dynFields, allowFuzzyHeaders);
                string cName = ext.TryGetValue("الاسم", out var nVal) ? AppDatabase.CleanPersonDisplayName(nVal) : "";
                if (string.IsNullOrWhiteSpace(cName) || AppDatabase.IsGroupTitleAsName(cName))
                    cName = AppDatabase.CleanPersonDisplayName(card.Sender);

                if (string.IsNullOrWhiteSpace(cName) || AppDatabase.IsGroupTitleAsName(cName))
                    continue;

                var existingMatch = db.FindMatchingStudent(ctx, card.Sender, cName, allowContactLookup: false);
                if (existingMatch != null) continue;

                string comp = AppDatabase.NormalizePersonCompact(cName);
                if (string.IsNullOrEmpty(comp) || knownCompactNames.Contains(comp))
                    continue;

                if (!unregMap.TryGetValue(comp, out var cand))
                {
                    string phone = ArabicHelper.CleanPhone(card.Sender);
                    unregMap[comp] = new UnregisteredCandidate
                    {
                        Name = cName,
                        Phone = phone.Length >= 7 ? phone : "",
                        CardCount = 1
                    };
                }
                else
                {
                    cand.CardCount++;
                }
            }
            catch { }
        }

        return unregMap.Values
            .OrderByDescending(x => x.CardCount)
            .ThenBy(x => x.Name)
            .ToList();
    }

    public static (int AddedStudents, int SavedCards, int FailedCards, string SummaryMessage) ImportCardsBatch(
        Context ctx,
        AppDatabase db,
        List<ExtractedChatCard> cards,
        List<UnregisteredCandidate> studentsToAdd)
    {
        int addedSt = 0;
        int saved = 0;
        int failed = 0;
        var touchedStudents = new HashSet<string>(StringComparer.Ordinal);

        var orderedCards = cards
            .OrderBy(c => c.Timestamp ?? DateTime.MaxValue)
            .ThenBy(c => c.SequenceOrder)
            .ToList();

        var wDb = db.WritableDatabase!;
        wDb.BeginTransaction();
        db.BeginBatchCache();
        try
        {
            foreach (var st in studentsToAdd)
            {
                try
                {
                    if (db.AddStudent(st.Phone, st.Name))
                        addedSt++;
                }
                catch { }
            }

            foreach (var card in orderedCards)
            {
                try
                {
                    var res = db.ProcessAndRecordCard(
                        ctx,
                        card.Sender,
                        card.CardText,
                        card.Timestamp,
                        isFromChatExport: true);

                    if (!string.IsNullOrEmpty(res.Status))
                    {
                        saved++;
                        if (!string.IsNullOrWhiteSpace(res.StudentName))
                            touchedStudents.Add(res.StudentName);
                    }
                }
                catch
                {
                    failed++;
                }
            }

            db.TrimIgnoredMessages();
            wDb.SetTransactionSuccessful();
        }
        finally
        {
            db.EndBatchCache();
            wDb.EndTransaction();
        }

        foreach (var st in db.GetAllStudents())
        {
            if (touchedStudents.Contains(st.Name))
            {
                try { db.RecalculateStudentProgress(st.StudentKey, st.Name); } catch { }
            }
        }

        int queued = db.GetIgnoredMessagesCount();
        var sb = new StringBuilder();
        sb.AppendLine("✅ اكتمل استيراد محادثة واتساب بدقة:");
        sb.AppendLine($"• البطاقات المسجّلة: {saved}");
        if (addedSt > 0)
            sb.AppendLine($"• الطلاب الجدد المضافون: {addedSt}");
        if (queued > 0)
            sb.AppendLine($"• الرسائل المحوّلة لصندوق المراجعة: {queued}");
        if (failed > 0)
            sb.AppendLine($"• البطاقات المتعذرة المتجاوزة: {failed}");

        return (addedSt, saved, failed, sb.ToString().TrimEnd());
    }

    private static string StripEditedTag(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text
            .Replace("<تم تعديل هذه الرسالة>", "")
            .Replace("<This message was edited>", "");
    }

    private static bool IsSystemEventSender(string sender)
    {
        if (string.IsNullOrWhiteSpace(sender)) return false;
        string norm = ArabicHelper.Normalize(sender).ToLowerInvariant();
        return norm == "whatsapp" || norm == "system" || norm == "النظام" || norm == "واتساب";
    }

    private static bool IsSystemNoiseText(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        string norm = ArabicHelper.Normalize(line).ToLowerInvariant();
        return SystemNoisePhrases.Any(p => norm.Contains(p));
    }

    private static string CleanControlAndDigits(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        return input
            .Replace("\u200E", "").Replace("\u200F", "").Replace("\u200B", "").Replace("\uFEFF", "")
            .Replace("\u202A", "").Replace("\u202B", "").Replace("\u202C", "")
            .Replace("\u202D", "").Replace("\u202E", "")
            .Replace("\u2066", "").Replace("\u2067", "").Replace("\u2068", "").Replace("\u2069", "")
            .Replace('٠', '0').Replace('١', '1').Replace('٢', '2').Replace('٣', '3').Replace('٤', '4')
            .Replace('٥', '5').Replace('٦', '6').Replace('٧', '7').Replace('٨', '8').Replace('٩', '9')
            .Replace('۰', '0').Replace('۱', '1').Replace('۲', '2').Replace('۳', '3').Replace('۴', '4')
            .Replace('۵', '5').Replace('۶', '6').Replace('۷', '7').Replace('۸', '8').Replace('۹', '9');
    }

    public static string GetDisplayName(Context ctx, Android.Net.Uri uri)
    {
        try
        {
            using var c = ctx.ContentResolver?.Query(uri, new[] { "_display_name" }, null, null, null);
            if (c != null && c.MoveToFirst()) return c.GetString(0) ?? "";
        }
        catch { }
        return uri.LastPathSegment ?? "";
    }
}
