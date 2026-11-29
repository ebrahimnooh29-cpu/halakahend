#pragma warning disable CS0618, CA1416, CA1422

using Android.App;
using Android.Content;
using Android.OS;
using Android.Service.Notification;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace HalaqaAttendance;

// ============================================================
// 6. خدمة التقاط إشعارات الواتساب (مع الرد التلقائي الآمن على أخطاء التسميع فقط)
// ============================================================
[Service(Name = "com.yasser.halaqaattendance.WhatsAppListener",
         Label = "راصد بطاقات الحضور",
         Permission = "android.permission.BIND_NOTIFICATION_LISTENER_SERVICE",
         Exported = true)]
[IntentFilter(new[] { "android.service.notification.NotificationListenerService" })]
public class WhatsAppListener : NotificationListenerService
{
    private static readonly object DedupLock = new();
    private static readonly Dictionary<string, long> RecentFingerprints = new();
    private static readonly Dictionary<string, long> RecentAutoReplies = new();

    private static bool IsDuplicateNotification(string sender, string text, long timestampMs)
    {
        string normText = ArabicHelper.NormalizeCompact(text);
        if (string.IsNullOrEmpty(normText)) return true;

        long timeBucket = timestampMs > 0 ? (timestampMs / 60000L) : 0L;
        string fingerprint = $"{AppDatabase.NormalizePersonCompact(sender)}|{timeBucket}|{normText}";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (DedupLock)
        {
            if (RecentFingerprints.Count > 120)
            {
                var expired = RecentFingerprints
                    .Where(kv => nowMs - kv.Value > 10 * 60 * 1000L)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in expired) RecentFingerprints.Remove(k);
            }

            if (RecentFingerprints.TryGetValue(fingerprint, out long prevSeen) && (nowMs - prevSeen) < 5 * 60 * 1000L)
                return true;

            RecentFingerprints[fingerprint] = nowMs;
            return false;
        }
    }

    private static bool IsSystemSummaryNoise(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string norm = ArabicHelper.Normalize(text);
        if (Regex.IsMatch(norm, @"^\d+\s*(رسايل|رسائل|رساله)\s*(جديده)?$")) return true;
        if (norm.Contains("هذه الرساله تم حذفها") || norm.Contains("تم حذف هذه الرساله") ||
            norm.Contains("مكالمه صوتيه فائته") || norm.Contains("مكالمه فيديو فائته"))
            return true;
        return false;
    }

    private void TryAutoReplyForRecitationError(
        StatusBarNotification sbn,
        ISharedPreferences? prefs,
        string studentName,
        string status,
        Dictionary<string, string> processedFields)
    {
        if (prefs == null || status != "حاضر" || string.IsNullOrWhiteSpace(studentName)) return;

        bool autoReplyGeneral = prefs.GetBoolean("AutoReplyRecitationErrors", false);
        bool autoReplySeq = prefs.GetBoolean("DevCheckSurahSequence", true) &&
                            prefs.GetBoolean("AutoReplySurahSequence", false);
        if (!autoReplyGeneral && !autoReplySeq) return;

        string warning = "";
        if (processedFields.TryGetValue(AppDatabase.AutoReplyWarningFieldKey, out var eligibleWarn))
            warning = eligibleWarn ?? "";
        else if (autoReplyGeneral && processedFields.TryGetValue(AppDatabase.WarningFieldKey, out var fallbackWarn))
            warning = fallbackWarn ?? "";

        if (string.IsNullOrWhiteSpace(warning))
            return;

        string replyKey = $"{AppDatabase.NormalizePersonCompact(studentName)}|{ArabicHelper.NormalizeCompact(warning)}";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (DedupLock)
        {
            if (RecentAutoReplies.TryGetValue(replyKey, out long lastSent) && (nowMs - lastSent) < 15 * 60 * 1000L)
                return;
            RecentAutoReplies[replyKey] = nowMs;
        }

        string template = prefs.GetString("TemplateAutoReply", "")?.Trim() ?? "";
        string replyMessage = string.IsNullOrWhiteSpace(template)
            ? $"⚠️ تنبيه للأخ ({studentName}):\n{warning}\nيرجى مراجعة التسميع وتصحيحه مشكوراً."
            : template.Replace("{الاسم}", studentName).Replace("{التنبيه}", warning);

        SendDirectReplyToNotification(sbn, replyMessage);
    }

    private void SendDirectReplyToNotification(StatusBarNotification sbn, string replyText)
    {
        try
        {
            var actions = sbn.Notification?.Actions;
            if (actions == null || actions.Count == 0) return;

            foreach (var action in actions)
            {
                var remoteInputs = action.GetRemoteInputs();
                if (remoteInputs == null || remoteInputs.Length == 0 || action.ActionIntent == null)
                    continue;

                var replyIntent = new Intent();
                var bundle = new Bundle();
                foreach (var ri in remoteInputs)
                {
                    if (!string.IsNullOrEmpty(ri.ResultKey))
                        bundle.PutCharSequence(ri.ResultKey, replyText);
                }

                Android.App.RemoteInput.AddResultsToIntent(remoteInputs, replyIntent, bundle);
                action.ActionIntent.Send(this, Result.Ok, replyIntent);
                break;
            }
        }
        catch { }
    }

    public override void OnNotificationPosted(StatusBarNotification? sbn)
    {
        if (sbn == null) return;
        string pkg = sbn.PackageName ?? "";
        if (pkg != "com.whatsapp" && pkg != "com.whatsapp.w4b") return;

        var extras = sbn.Notification?.Extras;
        if (extras == null) return;

        DateTime postTime = DateTimeOffset.FromUnixTimeMilliseconds(sbn.PostTime).LocalDateTime;

        string title = extras.GetCharSequence(Notification.ExtraTitle)?.ToString() ?? "";
        string convTitle = extras.GetCharSequence(Notification.ExtraConversationTitle)?.ToString() ?? "";
        string bigText = extras.GetCharSequence(Notification.ExtraBigText)?.ToString()
                         ?? extras.GetCharSequence(Notification.ExtraText)?.ToString() ?? "";

        var prefs = GetSharedPreferences("HalaqaPrefs", FileCreationMode.Private);
        prefs?.Edit()?.PutString("LastListenerSeen", DateTime.Now.ToString("HH:mm"))?.Apply();

        string targetGroup = prefs?.GetString("TargetGroup", "")?.Trim() ?? "";
        if (!string.IsNullOrEmpty(targetGroup))
        {
            string normTarget = ArabicHelper.Normalize(targetGroup);
            bool matchesGroup = ArabicHelper.Normalize(title).Contains(normTarget) ||
                                ArabicHelper.Normalize(convTitle).Contains(normTarget);
            if (!matchesGroup) return;
        }

        using var db = new AppDatabase(this);
        bool processedFromBundle = false;

        var msgBundles = extras.GetParcelableArray(Notification.ExtraMessages);
        if (msgBundles != null && msgBundles.Length > 0)
        {
            foreach (var item in msgBundles)
            {
                if (item is Bundle b)
                {
                    string mText = b.GetCharSequence("text")?.ToString() ?? "";
                    if (CardParser.IsReactionNotification(mText) || IsSystemSummaryNoise(mText)) continue;

                    long msgMs = b.GetLong("time", 0);
                    DateTime msgTime = msgMs > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(msgMs).LocalDateTime
                        : postTime;

                    string mSender = b.GetCharSequence("sender")?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(mSender) && Build.VERSION.SdkInt >= BuildVersionCodes.P)
                    {
                        var person = b.GetParcelable("sender_person") as Android.App.Person;
                        mSender = person?.Name?.ToString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(mSender)) mSender = ExtractSenderFromTitle(title);
                    (mSender, mText) = ResolveGroupInlineSender(mSender, mText, convTitle, targetGroup);

                    if (IsDuplicateNotification(mSender, mText, msgMs > 0 ? msgMs : sbn.PostTime))
                    {
                        processedFromBundle = true;
                        continue;
                    }

                    if (CardParser.DetectCardType(mText) != null)
                    {
                        var res = db.ProcessAndRecordCard(this, mSender, mText, msgTime);
                        RecordHeartbeat(prefs, res.StudentName);
                        TryAutoReplyForRecitationError(sbn, prefs, res.StudentName, res.Status, res.ProcessedFields);
                        processedFromBundle = true;
                    }
                    else if (CardParser.LooksLikePotentialReport(mText))
                    {
                        db.AddIgnoredMessage(mSender, mText, msgTime, "❓ صيغة رسالة غير مطابقة");
                        processedFromBundle = true;
                    }
                }
            }
        }

        if (!processedFromBundle && !CardParser.IsReactionNotification(bigText) && !IsSystemSummaryNoise(bigText))
        {
            string sender = ExtractSenderFromTitle(title);
            (sender, bigText) = ResolveGroupInlineSender(sender, bigText, convTitle, targetGroup);

            if (IsDuplicateNotification(sender, bigText, sbn.PostTime))
                return;

            if (CardParser.DetectCardType(bigText) != null)
            {
                var multi = CardParser.SplitMultipleMessages(bigText);
                if (multi.Count > 1)
                {
                    foreach (var mc in multi)
                    {
                        string useSender = string.IsNullOrWhiteSpace(mc.Sender) ? sender : mc.Sender;
                        var res = db.ProcessAndRecordCard(this, useSender, mc.CardText, mc.Timestamp ?? postTime);
                        RecordHeartbeat(prefs, res.StudentName);
                        TryAutoReplyForRecitationError(sbn, prefs, res.StudentName, res.Status, res.ProcessedFields);
                    }
                }
                else
                {
                    var res = db.ProcessAndRecordCard(this, sender, bigText, postTime);
                    RecordHeartbeat(prefs, res.StudentName);
                    TryAutoReplyForRecitationError(sbn, prefs, res.StudentName, res.Status, res.ProcessedFields);
                }
            }
            else
            {
                bool capturedFromLines = false;
                var textLines = extras.GetCharSequenceArray(Notification.ExtraTextLines);
                if (textLines != null)
                {
                    foreach (var ln in textLines)
                    {
                        string lText = ln?.ToString() ?? "";
                        var (lineSender, cleanLineText) = ResolveGroupInlineSender(sender, lText, convTitle, targetGroup);
                        if (CardParser.DetectCardType(cleanLineText) != null)
                        {
                            var res = db.ProcessAndRecordCard(this, lineSender, cleanLineText, postTime);
                            RecordHeartbeat(prefs, res.StudentName);
                            TryAutoReplyForRecitationError(sbn, prefs, res.StudentName, res.Status, res.ProcessedFields);
                            capturedFromLines = true;
                        }
                    }
                }
                if (!capturedFromLines && CardParser.LooksLikePotentialReport(bigText))
                {
                    db.AddIgnoredMessage(sender, bigText, postTime, "❓ صيغة رسالة غير مطابقة");
                }
            }
        }
    }

    private static (string Sender, string CleanText) ResolveGroupInlineSender(
        string sender, string text, string convTitle, string targetGroup)
    {
        if (string.IsNullOrWhiteSpace(text)) return (sender, text);

        string normSender = ArabicHelper.Normalize(sender);
        bool senderLooksLikeGroup =
            string.IsNullOrWhiteSpace(normSender) ||
            AppDatabase.IsGroupTitleAsName(sender) ||
            (!string.IsNullOrWhiteSpace(convTitle) && normSender == ArabicHelper.Normalize(convTitle)) ||
            (!string.IsNullOrWhiteSpace(targetGroup) && normSender.Contains(ArabicHelper.Normalize(targetGroup)));

        if (!senderLooksLikeGroup) return (sender, text);

        var m = Regex.Match(text, @"^\s*([^:\r\n]{2,55})\s*[:：]\s*(.+)$", RegexOptions.Singleline);
        if (!m.Success) return (sender, text);

        string prefix = m.Groups[1].Value.Trim();
        string normPrefix = ArabicHelper.Normalize(prefix);

        string[] fieldPrefixes = {
            "الاسم", "اسم الطالب", "اليوم", "التاريخ", "التسميع",
            "التلقين", "التجويد", "السبب", "المراجعه", "شيخ الحلقه"
        };
        if (fieldPrefixes.Any(fp => normPrefix == fp || normPrefix.StartsWith(fp + " ")))
            return (sender, text);

        return (prefix, m.Groups[2].Value.TrimStart());
    }

    private static void RecordHeartbeat(ISharedPreferences? prefs, string studentName)
    {
        if (prefs == null || string.IsNullOrWhiteSpace(studentName)) return;
        prefs.Edit()?
            .PutString("LastAutoCapture", $"{DateTime.Now:HH:mm} ({studentName})")?
            .Apply();
    }

    private static string ExtractSenderFromTitle(string title) =>
        string.IsNullOrWhiteSpace(title) ? "" : (title.Contains(':') ? title.Split(':').Last().Trim() : title.Trim());
}
