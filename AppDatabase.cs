#pragma warning disable CS0618, CA1416, CA1422

using Android.Content;
using Android.Content.PM;
using Android.Database.Sqlite;
using Android.Provider;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HalaqaAttendance;

// ============================================================
// 4. نماذج البيانات وقاعدة البيانات SQLite (الإصدار 8)
// ============================================================
public class StudentRecord
{
    public int Id { get; set; }
    public string Phone { get; set; } = "";
    public string Name { get; set; } = "";
    public string Aliases { get; set; } = "";
    public int LastSurahIndex { get; set; } = -1;
    public int LastVerse { get; set; } = 0;
    public string AddedDate { get; set; } = "";

    public string StudentKey => AppDatabase.MakeStudentKey(Phone, Name);

    public IEnumerable<string> GetAllKnownNames()
    {
        if (!string.IsNullOrWhiteSpace(Name))
            yield return Name;

        if (!string.IsNullOrWhiteSpace(Aliases))
        {
            foreach (var a in Aliases.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = a.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed))
                    yield return trimmed;
            }
        }
    }
}

public class AttendanceRecord
{
    public string StudentKey { get; set; } = "";
    public string StudentPhone { get; set; } = "";
    public string StudentName { get; set; } = "";
    public string Status { get; set; } = "حاضر";
    public string RecordDate { get; set; } = "";
    public string HijriDate { get; set; } = "";
    public string RecordTime { get; set; } = "";
    public int RecitedVerses { get; set; } = 0;
    public Dictionary<string, string> Fields { get; set; } = new();
}

public class IgnoredMessageRecord
{
    public int Id { get; set; }
    public string Sender { get; set; } = "";
    public string MessageText { get; set; } = "";
    public string ReceivedAt { get; set; } = "";
    public long TimestampMs { get; set; }
    public string ReviewReason { get; set; } = "";
}

public class UnregisteredCandidate
{
    public string Name { get; set; } = "";
    public string Phone { get; set; } = "";
    public int CardCount { get; set; } = 1;
}

public class AppDatabase : SQLiteOpenHelper
{
    private const string DbName = "HalaqaDB.db";
    private const int DbVersion = 8;
    public const string WarningFieldKey = "_Warning";
    public const int MaxReviewQueueItems = 300;

    public static readonly string[] DefaultQuranFields =
    {
        "التسميع", "المراجعة الفردية", "المراجعة الجماعية", "التلقين"
    };

    private sealed class BatchStudentHistory
    {
        public int LastSurahIdx { get; set; } = -1;
        public int LastVerse { get; set; } = 0;
        public List<int> RecentDistinctSurahs { get; } = new(); // من الأقدم إلى الأحدث
        public HashSet<int> RecitedSurahs { get; } = new();

        public int InferDirection()
        {
            int upVotes = 0, downVotes = 0;
            int n = RecentDistinctSurahs.Count;
            int start = Math.Max(0, n - 5);
            for (int i = start + 1; i < n; i++)
            {
                int d = RecentDistinctSurahs[i] - RecentDistinctSurahs[i - 1];
                if (d > 0 && d <= 5) upVotes++;
                else if (d < 0 && d >= -5) downVotes++;
            }
            return upVotes > downVotes ? 1 : (downVotes > upVotes ? -1 : 0);
        }
    }

    private static bool _indexesEnsured = false;
    private List<StudentRecord>? _batchStudentsCache;
    private List<string>? _batchFieldsCache;
    private Dictionary<string, BatchStudentHistory>? _batchHistoryCache;
    private Dictionary<string, Dictionary<string, AttendanceRecord>>? _batchAttendanceByDateCache;

    public AppDatabase(Context context) : base(context, DbName, null, DbVersion) { }

    public override void OnOpen(SQLiteDatabase? db)
    {
        base.OnOpen(db);
        if (db != null && !db.IsReadOnly && !_indexesEnsured)
        {
            try
            {
                db.ExecSQL("CREATE INDEX IF NOT EXISTS idx_attendance_date ON Attendance(RecordDate)");
                db.ExecSQL("CREATE INDEX IF NOT EXISTS idx_attendance_key_date ON Attendance(StudentKey, RecordDate DESC)");
                _indexesEnsured = true;
            }
            catch { }
        }
    }

    public void BeginBatchCache()
    {
        _batchStudentsCache = GetAllStudentsInternal();
        _batchFieldsCache = GetDynamicFieldsInternal();
        _batchHistoryCache = new Dictionary<string, BatchStudentHistory>();
        _batchAttendanceByDateCache = new Dictionary<string, Dictionary<string, AttendanceRecord>>();
    }

    public void EndBatchCache()
    {
        _batchStudentsCache = null;
        _batchFieldsCache = null;
        _batchHistoryCache = null;
        _batchAttendanceByDateCache = null;
    }

    public static string CleanPersonDisplayName(string? rawName)
    {
        string s = ArabicHelper.StripDecorations(rawName);
        if (string.IsNullOrWhiteSpace(s)) return "";

        s = Regex.Replace(s, @"^(?:ط|الطالب|الطالبه|الطالبة|الشيخ|ش|أ|ا|الاستاذ|الأستاذ)\s*[/\\\-:]\s*", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^(?:الطالب|الطالبه|الطالبة)\s+(?=[\u0621-\u064A]{2,})", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    public static string NormalizePersonName(string? rawName)
    {
        string clean = CleanPersonDisplayName(rawName);
        string norm = ArabicHelper.Normalize(clean);
        if (string.IsNullOrEmpty(norm)) return "";

        norm = Regex.Replace(norm, @"\bعبد\s+(ال[\u0621-\u064A]{2,})", "عبد$1");
        norm = Regex.Replace(norm, @"\b(ابو|ابي|ابا)\s+(ال[\u0621-\u064A]{2,})", "$1$2");
        return Regex.Replace(norm, @"\s+", " ").Trim();
    }

    public static string NormalizePersonCompact(string? rawName) =>
        NormalizePersonName(rawName).Replace(" ", "");

    public static bool IsGroupTitleAsName(string? rawName)
    {
        string norm = ArabicHelper.Normalize(rawName);
        if (string.IsNullOrWhiteSpace(norm)) return true;
        return norm.Contains("حلقه") || norm.Contains("المقراه") ||
               norm.Contains("الدفعه") || norm.Contains("بطاقه الحضور") ||
               norm.Contains("بطاقه استيذان") || norm == "طالب غير مسجل";
    }

    public static string MakeStudentKey(string phone, string name)
    {
        string p9 = ArabicHelper.Last9Digits(phone);
        string nComp = NormalizePersonCompact(name);
        if (!string.IsNullOrEmpty(nComp))
            return string.IsNullOrEmpty(p9) ? $"NAME|{nComp}" : $"{p9}|{nComp}";
        return string.IsNullOrEmpty(p9) ? "UNKNOWN" : $"PHONE|{p9}";
    }

    public static HashSet<int> GetOffDays(ISharedPreferences prefs)
    {
        string raw = prefs.GetString("OffDays", "5") ?? "5";
        var set = new HashSet<int>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(part.Trim(), out int d) && d >= 0 && d <= 6) set.Add(d);
        return set;
    }

    public static (string StartIso, string EndIso) GetVacationRange(ISharedPreferences? prefs)
    {
        string s = prefs?.GetString("VacationStart", "")?.Trim() ?? "";
        string e = prefs?.GetString("VacationEnd", "")?.Trim() ?? "";
        if (!DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dtS))
            return ("", "");
        if (!DateTime.TryParseExact(e, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dtE))
            return ("", "");
        if (dtS > dtE) (dtS, dtE) = (dtE, dtS);
        return (dtS.ToString("yyyy-MM-dd"), dtE.ToString("yyyy-MM-dd"));
    }

    public static bool IsInVacationRange(string isoDate, ISharedPreferences? prefs)
    {
        var (vStart, vEnd) = GetVacationRange(prefs);
        if (string.IsNullOrEmpty(vStart) || string.IsNullOrEmpty(vEnd)) return false;
        return string.CompareOrdinal(isoDate, vStart) >= 0 && string.CompareOrdinal(isoDate, vEnd) <= 0;
    }

    public static bool IsOffDay(string isoDate, HashSet<int> offDays, ISharedPreferences? prefs = null)
    {
        if (prefs != null && IsInVacationRange(isoDate, prefs)) return true;
        if (offDays.Count == 0) return false;
        if (DateTime.TryParseExact(isoDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return offDays.Contains((int)dt.DayOfWeek);
        return false;
    }

    // 0: من بداية الفترة | 1: من أول حضور للطالب | 2: من تاريخ إضافة الطالب للقائمة
    public static int GetAbsenceStartMode(ISharedPreferences? prefs)
    {
        if (prefs == null) return 0;
        if (prefs.Contains("AbsenceStartMode"))
            return Math.Clamp(prefs.GetInt("AbsenceStartMode", 0), 0, 2);
        return prefs.GetBoolean("CountAbsenceFromFirstAttendance", false) ? 1 : 0;
    }

    public static string ResolveStudentEffectiveStartDate(StudentRecord st, string? firstAttendanceDate, int absenceMode)
    {
        if (absenceMode == 1)
            return firstAttendanceDate ?? "";
        if (absenceMode == 2)
        {
            if (!string.IsNullOrWhiteSpace(st.AddedDate))
                return st.AddedDate.Trim();
            return firstAttendanceDate ?? "";
        }
        return "";
    }

    public static int GetRecitationFormatStyle(ISharedPreferences? prefs) =>
        Math.Clamp(prefs?.GetInt("RecitationFormatStyle", 0) ?? 0, 0, 2);

    // 0: كآيات | 1: كسور | 2: كأوجه
    public static int GetRecitationPrintMode(ISharedPreferences? prefs) =>
        Math.Clamp(prefs?.GetInt("RecitationPrintMode", 0) ?? 0, 0, 2);

    public static string GetRecitationCustomTemplate(ISharedPreferences? prefs) =>
        prefs?.GetString("RecitationCustomTemplate", "")?.Trim() ?? "";

    public static HashSet<string> GetFormattedQuranFields(ISharedPreferences? prefs)
    {
        if (prefs == null || !prefs.Contains("FormattedQuranFields"))
            return new HashSet<string>(DefaultQuranFields);

        string raw = prefs.GetString("FormattedQuranFields", "") ?? "";
        var set = new HashSet<string>();
        foreach (var part in raw.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = part.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed)) set.Add(trimmed);
        }
        return set;
    }

    public static HashSet<string> GetRequiredFields(ISharedPreferences? prefs)
    {
        string raw = prefs?.GetString("RequiredFields", "") ?? "";
        var set = new HashSet<string>();
        foreach (var part in raw.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = part.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed)) set.Add(trimmed);
        }
        return set;
    }

    public static void SetFieldRequired(ISharedPreferences? prefs, string fieldKey, bool isRequired)
    {
        if (prefs == null || string.IsNullOrWhiteSpace(fieldKey)) return;
        var set = GetRequiredFields(prefs);
        if (isRequired) set.Add(fieldKey.Trim());
        else set.Remove(fieldKey.Trim());
        prefs.Edit()?.PutString("RequiredFields", string.Join("|", set))?.Apply();
    }

    public static void RenameRequiredField(ISharedPreferences? prefs, string oldKey, string newKey)
    {
        if (prefs == null || string.IsNullOrWhiteSpace(oldKey)) return;
        var set = GetRequiredFields(prefs);
        if (set.Remove(oldKey.Trim()) && !string.IsNullOrWhiteSpace(newKey))
        {
            set.Add(newKey.Trim());
            prefs.Edit()?.PutString("RequiredFields", string.Join("|", set))?.Apply();
        }
    }

    public static bool IsSenderAuthorizedForStudent(ISharedPreferences? prefs, string sender, string studentName)
    {
        if (prefs == null) return false;
        string sComp = NormalizePersonCompact(sender);
        string stComp = NormalizePersonCompact(studentName);
        if (string.IsNullOrEmpty(sComp) || string.IsNullOrEmpty(stComp)) return false;

        string raw = prefs.GetString("AuthorizedProxySenders", "") ?? "";
        string pair = $"{sComp}=>{stComp}";
        return raw.Split('|', StringSplitOptions.RemoveEmptyEntries).Contains(pair);
    }

    public static void AuthorizeSenderForStudent(ISharedPreferences? prefs, string sender, string studentName)
    {
        if (prefs == null) return;
        string sComp = NormalizePersonCompact(sender);
        string stComp = NormalizePersonCompact(studentName);
        if (string.IsNullOrEmpty(sComp) || string.IsNullOrEmpty(stComp)) return;

        string raw = prefs.GetString("AuthorizedProxySenders", "") ?? "";
        var list = raw.Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();
        string pair = $"{sComp}=>{stComp}";
        if (!list.Contains(pair))
        {
            list.Add(pair);
            prefs.Edit()?.PutString("AuthorizedProxySenders", string.Join("|", list))?.Apply();
        }
    }

    public static void RecordBackupNow(ISharedPreferences? prefs)
    {
        prefs?.Edit()?.PutString("LastBackupIso", DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))?.Apply();
    }

    public static (string Label, bool IsOverdue) GetLastBackupInfo(ISharedPreferences? prefs)
    {
        string raw = prefs?.GetString("LastBackupIso", "")?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(raw))
            return ("⚠️ لم يتم أخذ نسخة احتياطية بعد — يُنصح بحفظ نسخة لحماية السجلات", true);

        if (DateTime.TryParseExact(raw, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            double days = (DateTime.Now - dt).TotalDays;
            if (days >= 7.0)
                return ($"⚠️ آخر نسخة احتياطية: {raw} (قبل {(int)days} يوم — يُنصح بتحديثها)", true);
            return ($"✅ آخر نسخة احتياطية: {raw}", false);
        }

        return ($"آخر نسخة احتياطية: {raw}", false);
    }

    public override void OnCreate(SQLiteDatabase? db)
    {
        if (db == null) return;

        db.ExecSQL(@"CREATE TABLE IF NOT EXISTS Students (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Phone TEXT DEFAULT '',
                        Name TEXT NOT NULL,
                        Aliases TEXT DEFAULT '',
                        LastSurahIndex INTEGER DEFAULT -1,
                        LastVerse INTEGER DEFAULT 0,
                        AddedDate TEXT DEFAULT '',
                        UNIQUE(Phone, Name))");

        db.ExecSQL(@"CREATE TABLE IF NOT EXISTS DynamicFields (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        FieldKey TEXT UNIQUE)");

        db.ExecSQL(@"CREATE TABLE IF NOT EXISTS Attendance (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        StudentKey TEXT NOT NULL,
                        StudentPhone TEXT DEFAULT '',
                        StudentName TEXT NOT NULL,
                        Status TEXT NOT NULL,
                        RecordDate TEXT NOT NULL,
                        HijriDate TEXT DEFAULT '',
                        RecordTime TEXT DEFAULT '',
                        FieldsJson TEXT DEFAULT '{}',
                        RecitedVerses INTEGER DEFAULT 0,
                        UNIQUE(StudentKey, RecordDate))");

        db.ExecSQL(@"CREATE TABLE IF NOT EXISTS IgnoredMessages (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Sender TEXT DEFAULT '',
                        MessageText TEXT NOT NULL,
                        ReceivedAt TEXT NOT NULL,
                        TimestampMs INTEGER DEFAULT 0,
                        ReviewReason TEXT DEFAULT '')");

        string[] defaultFields = {
            "الاسم", "اليوم", "التاريخ", "التلقين", "التسميع",
            "المراجعة الفردية", "المراجعة الجماعية", "التجويد", "شيخ الحلقة", "السبب"
        };

        foreach (var field in defaultFields)
        {
            var values = new ContentValues();
            values.Put("FieldKey", field);
            db.InsertWithOnConflict("DynamicFields", null, values, Conflict.Ignore);
        }

        try
        {
            db.ExecSQL("CREATE INDEX IF NOT EXISTS idx_attendance_date ON Attendance(RecordDate)");
            db.ExecSQL("CREATE INDEX IF NOT EXISTS idx_attendance_key_date ON Attendance(StudentKey, RecordDate DESC)");
        }
        catch { }
    }

    public override void OnUpgrade(SQLiteDatabase? db, int oldVersion, int newVersion)
    {
        if (db == null) return;
        if (oldVersion < 4)
        {
            try
            {
                db.ExecSQL(@"CREATE TABLE IF NOT EXISTS Students_v4 (
                                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                                Phone TEXT DEFAULT '',
                                Name TEXT NOT NULL,
                                Aliases TEXT DEFAULT '',
                                LastSurahIndex INTEGER DEFAULT -1,
                                LastVerse INTEGER DEFAULT 0,
                                AddedDate TEXT DEFAULT '',
                                UNIQUE(Phone, Name))");

                try
                {
                    db.ExecSQL(@"INSERT OR IGNORE INTO Students_v4 (Phone, Name, LastSurahIndex, LastVerse)
                                 SELECT COALESCE(Phone,''), COALESCE(Name,''), COALESCE(LastSurahIndex,-1), 0 FROM Students");
                }
                catch
                {
                    db.ExecSQL(@"INSERT OR IGNORE INTO Students_v4 (Phone, Name)
                                 SELECT COALESCE(Phone,''), COALESCE(Name,'') FROM Students");
                }
                db.ExecSQL("DROP TABLE IF EXISTS Students");
                db.ExecSQL("ALTER TABLE Students_v4 RENAME TO Students");

                db.ExecSQL(@"CREATE TABLE IF NOT EXISTS Attendance_v4 (
                                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                                StudentKey TEXT NOT NULL,
                                StudentPhone TEXT DEFAULT '',
                                StudentName TEXT NOT NULL,
                                Status TEXT NOT NULL,
                                RecordDate TEXT NOT NULL,
                                HijriDate TEXT DEFAULT '',
                                RecordTime TEXT DEFAULT '',
                                FieldsJson TEXT DEFAULT '{}',
                                RecitedVerses INTEGER DEFAULT 0,
                                UNIQUE(StudentKey, RecordDate))");

                using (var c = db.RawQuery("SELECT StudentPhone, StudentName, Status, RecordDate, RecordTime, FieldsJson FROM Attendance", null))
                {
                    while (c != null && c.MoveToNext())
                    {
                        string sp = c.GetString(0) ?? "";
                        string sn = c.GetString(1) ?? "";
                        string st = c.GetString(2) ?? "حاضر";
                        string rd = c.GetString(3) ?? "";
                        string rt = c.GetString(4) ?? "";
                        string fj = c.GetString(5) ?? "{}";

                        var v = new ContentValues();
                        v.Put("StudentKey", MakeStudentKey(sp, sn));
                        v.Put("StudentPhone", sp);
                        v.Put("StudentName", sn);
                        v.Put("Status", st);
                        v.Put("RecordDate", rd);
                        v.Put("HijriDate", ArabicHelper.ToHijriFromIso(rd));
                        v.Put("RecordTime", rt);
                        v.Put("FieldsJson", fj);
                        v.Put("RecitedVerses", 0);
                        db.InsertWithOnConflict("Attendance_v4", null, v, Conflict.Replace);
                    }
                }
                db.ExecSQL("DROP TABLE IF EXISTS Attendance");
                db.ExecSQL("ALTER TABLE Attendance_v4 RENAME TO Attendance");
            }
            catch { OnCreate(db); }
        }

        if (oldVersion < 5)
        {
            try { db.ExecSQL("ALTER TABLE Attendance ADD COLUMN RecitedVerses INTEGER DEFAULT 0"); } catch { }
            db.ExecSQL(@"CREATE TABLE IF NOT EXISTS IgnoredMessages (
                            Id INTEGER PRIMARY KEY AUTOINCREMENT,
                            Sender TEXT DEFAULT '',
                            MessageText TEXT NOT NULL,
                            ReceivedAt TEXT NOT NULL,
                            TimestampMs INTEGER DEFAULT 0,
                            ReviewReason TEXT DEFAULT '')");
        }

        if (oldVersion < 6)
        {
            try { db.ExecSQL("ALTER TABLE Students ADD COLUMN Aliases TEXT DEFAULT ''"); } catch { }
        }

        if (oldVersion < 7)
        {
            try { db.ExecSQL("ALTER TABLE IgnoredMessages ADD COLUMN ReviewReason TEXT DEFAULT ''"); } catch { }
            try { db.ExecSQL("DELETE FROM Students WHERE Name = 'طالب غير مسجل'"); } catch { }
            try { db.ExecSQL("DELETE FROM Attendance WHERE StudentName = 'طالب غير مسجل'"); } catch { }
        }

        if (oldVersion < 8)
        {
            try { db.ExecSQL("ALTER TABLE Students ADD COLUMN AddedDate TEXT DEFAULT ''"); } catch { }
        }
    }

    public (bool Success, string Summary) MergeExternalDatabaseBytes(byte[] extData)
    {
        if (extData == null || extData.Length < 16 || Encoding.ASCII.GetString(extData, 0, 15) != "SQLite format 3")
            return (false, "الملف المختار ليس قاعدة بيانات SQLite صالحة.");

        string tempPath = Path.Combine(Path.GetTempPath(), $"merge_ext_{Guid.NewGuid():N}.db");
        SQLiteDatabase? extDb = null;

        try
        {
            File.WriteAllBytes(tempPath, extData);
            extDb = SQLiteDatabase.OpenDatabase(tempPath, null, DatabaseOpenFlags.OpenReadonly);
            if (extDb == null)
                return (false, "تعذر فتح قاعدة البيانات الخارجية للقراءة.");

            int addedFields = 0;
            int addedStudents = 0;
            int mergedStudents = 0;
            int mergedAttendance = 0;
            int addedIgnored = 0;

            var wDb = WritableDatabase!;
            wDb.BeginTransaction();
            BeginBatchCache();

            try
            {
                // 1. دمج الحقول الديناميكية
                try
                {
                    using var cFields = extDb.RawQuery("SELECT FieldKey FROM DynamicFields", null);
                    while (cFields != null && cFields.MoveToNext())
                    {
                        string fk = cFields.GetString(0) ?? "";
                        if (!string.IsNullOrWhiteSpace(fk) && AddDynamicField(fk))
                            addedFields++;
                    }
                }
                catch { }

                // 2. دمج الطلاب (مع دعم قواعد البيانات القديمة والجديدة بعمود AddedDate)
                var currentStudents = GetAllStudentsInternal();
                var extStudents = new List<StudentRecord>();
                bool hasAddedDateCol = false;
                try
                {
                    using var cInfo = extDb.RawQuery("PRAGMA table_info(Students)", null);
                    while (cInfo != null && cInfo.MoveToNext())
                    {
                        if (string.Equals(cInfo.GetString(1), "AddedDate", StringComparison.OrdinalIgnoreCase))
                            hasAddedDateCol = true;
                    }
                }
                catch { }

                try
                {
                    string stQuery = hasAddedDateCol
                        ? "SELECT Phone, Name, Aliases, LastSurahIndex, LastVerse, AddedDate FROM Students"
                        : "SELECT Phone, Name, Aliases, LastSurahIndex, LastVerse FROM Students";
                    using var cSt = extDb.RawQuery(stQuery, null);
                    while (cSt != null && cSt.MoveToNext())
                    {
                        extStudents.Add(new StudentRecord
                        {
                            Phone = cSt.GetString(0) ?? "",
                            Name = cSt.GetString(1) ?? "",
                            Aliases = cSt.IsNull(2) ? "" : (cSt.GetString(2) ?? ""),
                            LastSurahIndex = cSt.IsNull(3) ? -1 : cSt.GetInt(3),
                            LastVerse = cSt.IsNull(4) ? 0 : cSt.GetInt(4),
                            AddedDate = (hasAddedDateCol && !cSt.IsNull(5)) ? (cSt.GetString(5) ?? "") : ""
                        });
                    }
                }
                catch { }

                foreach (var es in extStudents)
                {
                    string cleanName = CleanPersonDisplayName(es.Name);
                    if (string.IsNullOrWhiteSpace(cleanName) || IsGroupTitleAsName(cleanName))
                        continue;

                    string comp = NormalizePersonCompact(cleanName);
                    var existing = currentStudents.FirstOrDefault(s =>
                        s.GetAllKnownNames().Any(kn => NormalizePersonCompact(kn) == comp));

                    if (existing == null)
                    {
                        var v = new ContentValues();
                        v.Put("Phone", ArabicHelper.CleanPhone(es.Phone));
                        v.Put("Name", cleanName);
                        v.Put("Aliases", es.Aliases ?? "");
                        v.Put("LastSurahIndex", es.LastSurahIndex);
                        v.Put("LastVerse", es.LastVerse);
                        v.Put("AddedDate", !string.IsNullOrWhiteSpace(es.AddedDate) ? es.AddedDate : DateTime.Now.ToString("yyyy-MM-dd"));
                        if (wDb.InsertWithOnConflict("Students", null, v, Conflict.Ignore) != -1)
                            addedStudents++;
                    }
                    else
                    {
                        mergedStudents++;
                        var upd = new ContentValues();
                        bool needsUpdate = false;
                        if (string.IsNullOrEmpty(existing.Phone) && !string.IsNullOrEmpty(es.Phone))
                        {
                            upd.Put("Phone", ArabicHelper.CleanPhone(es.Phone));
                            needsUpdate = true;
                        }
                        if (!string.IsNullOrWhiteSpace(es.AddedDate) &&
                            (string.IsNullOrWhiteSpace(existing.AddedDate) || string.CompareOrdinal(es.AddedDate, existing.AddedDate) < 0))
                        {
                            upd.Put("AddedDate", es.AddedDate);
                            needsUpdate = true;
                        }
                        if (needsUpdate)
                            wDb.Update("Students", upd, "Id = ?", new[] { existing.Id.ToString() });

                        foreach (var kn in es.GetAllKnownNames())
                            AddStudentAlias(existing.Id, kn);
                    }
                }

                currentStudents = GetAllStudentsInternal();

                // 3. دمج سجلات الحضور والإنجاز
                try
                {
                    using var cAtt = extDb.RawQuery(
                        "SELECT StudentPhone, StudentName, Status, RecordDate, HijriDate, RecordTime, FieldsJson, RecitedVerses FROM Attendance",
                        null);

                    while (cAtt != null && cAtt.MoveToNext())
                    {
                        string rawPhone = cAtt.GetString(0) ?? "";
                        string rawName = cAtt.GetString(1) ?? "";
                        string cleanName = CleanPersonDisplayName(rawName);
                        if (string.IsNullOrWhiteSpace(cleanName) || IsGroupTitleAsName(cleanName))
                            continue;

                        string status = cAtt.GetString(2) ?? "حاضر";
                        string recDate = cAtt.GetString(3) ?? "";
                        if (string.IsNullOrWhiteSpace(recDate)) continue;

                        string hijri = cAtt.IsNull(4) || string.IsNullOrEmpty(cAtt.GetString(4))
                            ? ArabicHelper.ToHijriFromIso(recDate)
                            : cAtt.GetString(4)!;
                        string recTime = cAtt.GetString(5) ?? "";
                        var extFields = JsonSerializer.Deserialize<Dictionary<string, string>>(cAtt.GetString(6) ?? "{}") ?? new();
                        int extVerses = cAtt.IsNull(7) ? 0 : cAtt.GetInt(7);

                        string comp = NormalizePersonCompact(cleanName);
                        var matchedStudent = currentStudents.FirstOrDefault(s =>
                            s.GetAllKnownNames().Any(kn => NormalizePersonCompact(kn) == comp));

                        string finalPhone = matchedStudent?.Phone ?? ArabicHelper.CleanPhone(rawPhone);
                        string finalName = matchedStudent?.Name ?? cleanName;
                        string finalKey = MakeStudentKey(finalPhone, finalName);

                        var existingDayMap = GetAttendanceByDate(recDate);
                        if (existingDayMap.TryGetValue(finalKey, out var curRec))
                        {
                            string mergedStatus = (curRec.Status != "حاضر" && status == "حاضر") ? "حاضر" : curRec.Status;
                            var mergedFields = new Dictionary<string, string>(curRec.Fields);
                            foreach (var kv in extFields)
                            {
                                if (!string.IsNullOrWhiteSpace(kv.Value) && kv.Value != "لم يُحدد" &&
                                    (!mergedFields.TryGetValue(kv.Key, out var cv) || string.IsNullOrWhiteSpace(cv) || cv == "لم يُحدد"))
                                {
                                    mergedFields[kv.Key] = kv.Value;
                                }
                            }
                            mergedFields["الاسم"] = finalName;
                            if (mergedStatus == "حاضر") mergedFields["السبب"] = "";

                            int mergedVerses = Math.Max(ComputeRecordVerses(curRec), extVerses);
                            string mHijri = !string.IsNullOrEmpty(curRec.HijriDate) ? curRec.HijriDate : hijri;
                            string mTime = !string.IsNullOrEmpty(curRec.RecordTime) ? curRec.RecordTime : recTime;

                            SaveAttendanceRow(finalKey, finalPhone, finalName, mergedStatus, recDate, mHijri, mTime, mergedFields, mergedVerses);
                        }
                        else
                        {
                            extFields["الاسم"] = finalName;
                            if (status == "حاضر") extFields["السبب"] = "";
                            SaveAttendanceRow(finalKey, finalPhone, finalName, status, recDate, hijri, recTime, extFields, extVerses);
                        }

                        mergedAttendance++;
                    }
                }
                catch { }

                // 4. دمج رسائل المراجعة غير المكررة
                try
                {
                    var existingIgnored = new HashSet<string>(
                        GetIgnoredMessages().Select(x => $"{x.ReceivedAt}|{ArabicHelper.NormalizeCompact(x.MessageText)}"));

                    using var cIg = extDb.RawQuery("SELECT Sender, MessageText, ReceivedAt, TimestampMs, ReviewReason FROM IgnoredMessages", null);
                    while (cIg != null && cIg.MoveToNext())
                    {
                        string snd = cIg.GetString(0) ?? "";
                        string txt = cIg.GetString(1) ?? "";
                        string rAt = cIg.GetString(2) ?? "";
                        long tsMs = cIg.IsNull(3) ? 0 : cIg.GetLong(3);
                        string rsn = cIg.IsNull(4) ? "" : (cIg.GetString(4) ?? "");

                        string sig = $"{rAt}|{ArabicHelper.NormalizeCompact(txt)}";
                        if (!string.IsNullOrWhiteSpace(txt) && existingIgnored.Add(sig))
                        {
                            var iv = new ContentValues();
                            iv.Put("Sender", snd);
                            iv.Put("MessageText", txt);
                            iv.Put("ReceivedAt", rAt);
                            iv.Put("TimestampMs", tsMs);
                            iv.Put("ReviewReason", rsn);
                            wDb.Insert("IgnoredMessages", null, iv);
                            addedIgnored++;
                        }
                    }
                    TrimIgnoredMessages();
                }
                catch { }

                wDb.SetTransactionSuccessful();
            }
            finally
            {
                EndBatchCache();
                wDb.EndTransaction();
            }

            foreach (var st in GetAllStudents())
            {
                try { RecalculateStudentProgress(st.StudentKey, st.Name); } catch { }
            }

            var sb = new StringBuilder();
            sb.AppendLine("✅ تم دمج قاعدة البيانات بنجاح:");
            sb.AppendLine($"• طلاب جدد مضافون: {addedStudents} | طلاب مدموجون: {mergedStudents}");
            sb.AppendLine($"• سجلات حضور/إنجاز مدموجة: {mergedAttendance}");
            if (addedFields > 0) sb.AppendLine($"• حقول جديدة مضافة: {addedFields}");
            if (addedIgnored > 0) sb.AppendLine($"• رسائل مراجعة مضافة: {addedIgnored}");

            return (true, sb.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            return (false, $"حدث خطأ أثناء الدمج: {ex.Message}");
        }
        finally
        {
            try { extDb?.Close(); } catch { }
            try { extDb?.Dispose(); } catch { }
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    public void AddIgnoredMessage(string sender, string text, DateTime ts, string reviewReason = "")
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var db = WritableDatabase!;
        var v = new ContentValues();
        v.Put("Sender", CleanPersonDisplayName(sender));
        v.Put("MessageText", text.Trim());
        v.Put("ReceivedAt", ts.ToString("yyyy-MM-dd HH:mm"));
        v.Put("TimestampMs", new DateTimeOffset(ts).ToUnixTimeMilliseconds());
        v.Put("ReviewReason", reviewReason ?? "");
        db.Insert("IgnoredMessages", null, v);
        if (_batchStudentsCache == null)
            TrimIgnoredMessages();
    }

    public void TrimIgnoredMessages()
    {
        WritableDatabase!.ExecSQL(
            $"DELETE FROM IgnoredMessages WHERE Id NOT IN (SELECT Id FROM IgnoredMessages ORDER BY Id DESC LIMIT {MaxReviewQueueItems})");
    }

    public List<IgnoredMessageRecord> GetIgnoredMessages()
    {
        var list = new List<IgnoredMessageRecord>();
        var db = ReadableDatabase!;
        using var c = db.RawQuery("SELECT Id, Sender, MessageText, ReceivedAt, TimestampMs, ReviewReason FROM IgnoredMessages ORDER BY Id DESC", null);
        while (c != null && c.MoveToNext())
        {
            list.Add(new IgnoredMessageRecord
            {
                Id = c.GetInt(0),
                Sender = c.GetString(1) ?? "",
                MessageText = c.GetString(2) ?? "",
                ReceivedAt = c.GetString(3) ?? "",
                TimestampMs = c.GetLong(4),
                ReviewReason = c.IsNull(5) ? "" : (c.GetString(5) ?? "")
            });
        }
        return list;
    }

    public static string GetReviewCategory(string? reason)
    {
        string r = (reason ?? "").Trim();
        if (string.IsNullOrEmpty(r)) return "بدون سبب محدد";
        if (r.Contains("نص غير معروف")) return "⚠️ نص غير معروف في الأقسام القرآنية";
        if (r.Contains("تعارض اليوم")) return "⚠️ تعارض اليوم مع التاريخ";
        if (r.Contains("اختلاف الاسم")) return "⚠️ اختلاف اسم البطاقة عن المرسل";
        if (r.Contains("خانة التجويد")) return "⚠️ سور أو (سورت) داخل خانة التجويد";
        if (r.Contains("بطاقة ليومين")) return "⚠️ بطاقة ليومين بسورة واحدة";
        if (r.Contains("قسم إجباري ناقص")) return "⚠️ قسم إجباري ناقص";
        if (r.Contains("أقدم من 3 أيام")) return "⚠️ تاريخ بطاقة قديم (> 3 أيام)";
        if (r.Contains("قفزة كبيرة")) return "⚠️ قفزة كبيرة بين السور";
        if (r.Contains("بدون اسم طالب")) return "⚠️ بطاقة بدون اسم طالب";
        if (r.Contains("صيغة رسالة غير مطابقة")) return "❓ صيغة رسالة غير مطابقة";
        return r;
    }

    public List<(string Category, int Count)> GetIgnoredMessageCategoriesWithCounts()
    {
        return GetIgnoredMessages()
            .GroupBy(m => GetReviewCategory(m.ReviewReason))
            .Select(g => (Category: g.Key, Count: g.Count()))
            .OrderByDescending(x => x.Count)
            .ToList();
    }

    public int DeleteIgnoredMessagesByCategory(string category)
    {
        var ids = GetIgnoredMessages()
            .Where(m => GetReviewCategory(m.ReviewReason) == category)
            .Select(m => m.Id)
            .ToList();
        int deleted = 0;
        var wDb = WritableDatabase!;
        wDb.BeginTransaction();
        try
        {
            foreach (int id in ids)
                deleted += wDb.Delete("IgnoredMessages", "Id = ?", new[] { id.ToString() });
            wDb.SetTransactionSuccessful();
        }
        finally
        {
            wDb.EndTransaction();
        }
        return deleted;
    }

    public List<(string Reason, int Count)> GetIgnoredMessageReasonsWithCounts()
    {
        var list = new List<(string, int)>();
        using var c = ReadableDatabase!.RawQuery(
            "SELECT COALESCE(NULLIF(TRIM(ReviewReason), ''), 'بدون سبب محدد') AS R, COUNT(*) AS C FROM IgnoredMessages GROUP BY R ORDER BY C DESC",
            null);
        while (c != null && c.MoveToNext())
            list.Add((c.GetString(0) ?? "", c.GetInt(1)));
        return list;
    }

    public int DeleteIgnoredMessagesByReason(string reason)
    {
        if (reason == "بدون سبب محدد")
            return WritableDatabase!.Delete("IgnoredMessages", "ReviewReason IS NULL OR TRIM(ReviewReason) = ''", null);
        return WritableDatabase!.Delete("IgnoredMessages", "TRIM(ReviewReason) = ?", new[] { reason.Trim() });
    }

    public void UpdateIgnoredMessage(int id, string newSender, string newText)
    {
        var values = new ContentValues();
        values.Put("Sender", newSender);
        values.Put("MessageText", newText);
        WritableDatabase!.Update("IgnoredMessages", values, "Id = ?", new[] { id.ToString() });
    }

    public int GetIgnoredMessagesCount()
    {
        var db = ReadableDatabase!;
        using var c = db.RawQuery("SELECT COUNT(*) FROM IgnoredMessages", null);
        return (c != null && c.MoveToFirst()) ? c.GetInt(0) : 0;
    }

    public void DeleteIgnoredMessage(int id)
    {
        WritableDatabase!.Delete("IgnoredMessages", "Id = ?", new[] { id.ToString() });
    }

    public void ClearIgnoredMessages()
    {
        WritableDatabase!.Delete("IgnoredMessages", null, null);
    }

    public bool AddStudent(string phone, string name)
    {
        string cleanName = CleanPersonDisplayName(name);
        string cleanPhone = ArabicHelper.CleanPhone(phone);
        if (string.IsNullOrWhiteSpace(cleanName) || IsGroupTitleAsName(cleanName)) return false;

        string targetComp = NormalizePersonCompact(cleanName);
        var existing = GetAllStudents().FirstOrDefault(s =>
            s.GetAllKnownNames().Any(kn => NormalizePersonCompact(kn) == targetComp));

        if (existing != null)
        {
            if (string.IsNullOrEmpty(existing.Phone) && !string.IsNullOrEmpty(cleanPhone))
                UpdateStudent(existing.Id, existing.Phone, existing.Name, cleanPhone, existing.Name);
            return true;
        }

        var db = WritableDatabase!;
        var values = new ContentValues();
        values.Put("Phone", cleanPhone);
        values.Put("Name", cleanName);
        values.Put("Aliases", "");
        values.Put("AddedDate", DateTime.Now.ToString("yyyy-MM-dd"));
        bool inserted = db.InsertWithOnConflict("Students", null, values, Conflict.Ignore) != -1;
        if (inserted && _batchStudentsCache != null)
            _batchStudentsCache = GetAllStudentsInternal();
        return inserted;
    }

    public void AddStudentAlias(int studentId, string aliasName)
    {
        string cleanAlias = CleanPersonDisplayName(aliasName);
        if (studentId <= 0 || string.IsNullOrWhiteSpace(cleanAlias) || IsGroupTitleAsName(cleanAlias)) return;

        var student = GetAllStudents().FirstOrDefault(s => s.Id == studentId);
        if (student == null) return;

        string aliasComp = NormalizePersonCompact(cleanAlias);
        if (student.GetAllKnownNames().Any(kn => NormalizePersonCompact(kn) == aliasComp))
            return;

        var list = student.Aliases.Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();
        list.Add(cleanAlias);
        string updatedAliases = string.Join("|", list);

        var v = new ContentValues();
        v.Put("Aliases", updatedAliases);
        WritableDatabase!.Update("Students", v, "Id = ?", new[] { studentId.ToString() });
        if (_batchStudentsCache != null)
            _batchStudentsCache = GetAllStudentsInternal();
    }

    public void UpdateStudent(int id, string oldPhone, string oldName, string newPhone, string newName)
    {
        string cleanNewPhone = ArabicHelper.CleanPhone(newPhone);
        string cleanNewName = CleanPersonDisplayName(newName);
        if (string.IsNullOrWhiteSpace(cleanNewName) || IsGroupTitleAsName(cleanNewName)) return;

        string oldKey = MakeStudentKey(oldPhone, oldName);
        string newKey = MakeStudentKey(cleanNewPhone, cleanNewName);

        var db = WritableDatabase!;
        var v = new ContentValues();
        v.Put("Phone", cleanNewPhone);
        v.Put("Name", cleanNewName);
        db.Update("Students", v, "Id = ?", new[] { id.ToString() });

        var av = new ContentValues();
        av.Put("StudentKey", newKey);
        av.Put("StudentPhone", cleanNewPhone);
        av.Put("StudentName", cleanNewName);
        db.UpdateWithOnConflict("Attendance", av, "StudentKey = ?", new[] { oldKey }, Conflict.Replace);

        if (NormalizePersonCompact(oldName) != NormalizePersonCompact(cleanNewName))
            AddStudentAlias(id, oldName);

        if (_batchStudentsCache != null)
            _batchStudentsCache = GetAllStudentsInternal();
    }

    public void MergeStudents(StudentRecord source, StudentRecord target)
    {
        if (source.Id == target.Id) return;

        string srcKey = source.StudentKey;
        string tgtKey = target.StudentKey;
        string finalPhone = !string.IsNullOrEmpty(target.Phone) ? target.Phone : source.Phone;
        string newTgtKey = MakeStudentKey(finalPhone, target.Name);

        string mergedAddedDate = target.AddedDate;
        if (!string.IsNullOrWhiteSpace(source.AddedDate) &&
            (string.IsNullOrWhiteSpace(mergedAddedDate) || string.CompareOrdinal(source.AddedDate, mergedAddedDate) < 0))
        {
            mergedAddedDate = source.AddedDate;
        }

        var knownComp = new HashSet<string> { NormalizePersonCompact(target.Name) };
        var aliasList = new List<string>();
        foreach (var a in target.Aliases.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            string clean = CleanPersonDisplayName(a);
            string comp = NormalizePersonCompact(clean);
            if (!string.IsNullOrWhiteSpace(clean) && knownComp.Add(comp))
                aliasList.Add(clean);
        }
        foreach (var a in source.GetAllKnownNames())
        {
            string clean = CleanPersonDisplayName(a);
            string comp = NormalizePersonCompact(clean);
            if (!string.IsNullOrWhiteSpace(clean) && knownComp.Add(comp))
                aliasList.Add(clean);
        }
        string mergedAliases = string.Join("|", aliasList);

        var srcHistory = GetStudentAttendanceHistory(srcKey, 5000);
        var tgtHistory = GetStudentAttendanceHistory(tgtKey, 5000);
        var tgtHistoryByDate = new Dictionary<string, AttendanceRecord>();
        foreach (var r in tgtHistory)
            tgtHistoryByDate[r.RecordDate] = r;

        var db = WritableDatabase!;
        db.BeginTransaction();
        try
        {
            var stVals = new ContentValues();
            stVals.Put("Phone", finalPhone);
            stVals.Put("Aliases", mergedAliases);
            stVals.Put("AddedDate", mergedAddedDate ?? "");
            if (target.LastSurahIndex < 0 && source.LastSurahIndex >= 0)
            {
                stVals.Put("LastSurahIndex", source.LastSurahIndex);
                stVals.Put("LastVerse", source.LastVerse);
            }
            db.Update("Students", stVals, "Id = ?", new[] { target.Id.ToString() });

            if (newTgtKey != tgtKey)
            {
                var tgtAttVals = new ContentValues();
                tgtAttVals.Put("StudentKey", newTgtKey);
                tgtAttVals.Put("StudentPhone", finalPhone);
                tgtAttVals.Put("StudentName", target.Name);
                db.UpdateWithOnConflict("Attendance", tgtAttVals, "StudentKey = ?", new[] { tgtKey }, Conflict.Replace);
            }

            foreach (var sr in srcHistory)
            {
                string finalStatus;
                string finalHijri;
                string finalTime;
                Dictionary<string, string> finalFields;
                int finalVerses;

                if (tgtHistoryByDate.TryGetValue(sr.RecordDate, out var tr))
                {
                    finalStatus = (tr.Status != "حاضر" && sr.Status == "حاضر") ? "حاضر" : tr.Status;
                    finalHijri = !string.IsNullOrEmpty(tr.HijriDate) ? tr.HijriDate : sr.HijriDate;
                    finalTime = !string.IsNullOrEmpty(tr.RecordTime) ? tr.RecordTime : sr.RecordTime;
                    finalFields = new Dictionary<string, string>(tr.Fields);

                    foreach (var kv in sr.Fields)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Value) && kv.Value != "لم يُحدد" &&
                            (!finalFields.TryGetValue(kv.Key, out var tv) || string.IsNullOrWhiteSpace(tv) || tv == "لم يُحدد"))
                        {
                            finalFields[kv.Key] = kv.Value;
                        }
                    }
                    finalVerses = Math.Max(ComputeRecordVerses(tr), ComputeRecordVerses(sr));
                }
                else
                {
                    finalStatus = sr.Status;
                    finalHijri = sr.HijriDate;
                    finalTime = sr.RecordTime;
                    finalFields = new Dictionary<string, string>(sr.Fields);
                    finalVerses = ComputeRecordVerses(sr);
                }

                finalFields["الاسم"] = target.Name;
                if (finalStatus == "حاضر") finalFields["السبب"] = "";

                var rowVals = new ContentValues();
                rowVals.Put("StudentKey", newTgtKey);
                rowVals.Put("StudentPhone", finalPhone);
                rowVals.Put("StudentName", target.Name);
                rowVals.Put("Status", finalStatus);
                rowVals.Put("RecordDate", sr.RecordDate);
                rowVals.Put("HijriDate", finalHijri);
                rowVals.Put("RecordTime", finalTime);
                rowVals.Put("FieldsJson", JsonSerializer.Serialize(finalFields));
                rowVals.Put("RecitedVerses", finalVerses);

                db.InsertWithOnConflict("Attendance", null, rowVals, Conflict.Replace);
            }

            if (srcKey != newTgtKey)
                db.Delete("Attendance", "StudentKey = ?", new[] { srcKey });

            db.Delete("Students", "Id = ?", new[] { source.Id.ToString() });
            db.SetTransactionSuccessful();
        }
        finally
        {
            db.EndTransaction();
        }
        RecalculateStudentProgress(newTgtKey, target.Name);
    }

    public void UpdateStudentProgress(int studentId, int surahIdx, int lastVerse)
    {
        if (studentId <= 0 || surahIdx < 0) return;
        var v = new ContentValues();
        v.Put("LastSurahIndex", surahIdx);
        v.Put("LastVerse", lastVerse);
        WritableDatabase!.Update("Students", v, "Id = ?", new[] { studentId.ToString() });
    }

    public (int PrevSurahIdx, int PrevLastVerse, int InferredDirection, HashSet<int> RecitedSurahs)
        GetStudentRecitationHistoryInfo(string studentKey, string studentName, string beforeDateIso)
    {
        string targetComp = NormalizePersonCompact(studentName);

        // مسار سريع جداً في الذاكرة أثناء الاستيراد الجماعي (استعلام مفهرس واحد فقط لكل طالب ثم O(1) لبقية بطاقاته)
        if (_batchHistoryCache != null && !string.IsNullOrEmpty(targetComp))
        {
            if (_batchHistoryCache.TryGetValue(targetComp, out var cached))
                return (cached.LastSurahIdx, cached.LastVerse, cached.InferDirection(), cached.RecitedSurahs);

            var seeded = new BatchStudentHistory();
            int sPrev = -1, sVerse = 0;
            var sRecited = new HashSet<int>();
            var sRecent = new List<int>();
            using (var cSeed = ReadableDatabase!.RawQuery(
                "SELECT FieldsJson FROM Attendance WHERE StudentKey = ? AND Status = 'حاضر' AND RecordDate < ? ORDER BY RecordDate DESC, Id DESC LIMIT 20",
                new[] { studentKey, beforeDateIso }))
            {
                while (cSeed != null && cSeed.MoveToNext())
                    AccumulateHistoryRow(cSeed.GetString(0), ref sPrev, ref sVerse, sRecited, sRecent);
            }
            seeded.LastSurahIdx = sPrev;
            seeded.LastVerse = sVerse;
            foreach (var sr in sRecited) seeded.RecitedSurahs.Add(sr);
            for (int i = sRecent.Count - 1; i >= 0; i--)
                seeded.RecentDistinctSurahs.Add(sRecent[i]);

            _batchHistoryCache[targetComp] = seeded;
            return (seeded.LastSurahIdx, seeded.LastVerse, seeded.InferDirection(), seeded.RecitedSurahs);
        }

        int prevSurah = -1;
        int prevVerse = 0;
        var recitedSurahs = new HashSet<int>();
        var recentDistinctSurahs = new List<int>(); // من الأحدث إلى الأقدم

        // استعلام مفهرس مباشرة على StudentKey أولاً (أسرع بعشرات الأضعاف من المسح الكامل)
        using (var c = ReadableDatabase!.RawQuery(
            "SELECT FieldsJson FROM Attendance WHERE StudentKey = ? AND Status = 'حاضر' AND RecordDate < ? ORDER BY RecordDate DESC, Id DESC LIMIT 35",
            new[] { studentKey, beforeDateIso }))
        {
            while (c != null && c.MoveToNext())
                AccumulateHistoryRow(c.GetString(0), ref prevSurah, ref prevVerse, recitedSurahs, recentDistinctSurahs);
        }

        // احتياطي عند اختلاف StudentKey (مثلاً تغيّر رقم الهاتف)
        if (prevSurah < 0 && !string.IsNullOrEmpty(targetComp))
        {
            using var c2 = ReadableDatabase!.RawQuery(
                "SELECT StudentName, FieldsJson FROM Attendance WHERE Status = 'حاضر' AND RecordDate < ? ORDER BY RecordDate DESC, Id DESC LIMIT 60",
                new[] { beforeDateIso });
            while (c2 != null && c2.MoveToNext())
            {
                if (NormalizePersonCompact(c2.GetString(0) ?? "") != targetComp) continue;
                AccumulateHistoryRow(c2.GetString(1), ref prevSurah, ref prevVerse, recitedSurahs, recentDistinctSurahs);
                if (recentDistinctSurahs.Count >= 6) break;
            }
        }

        // استنتاج اتجاه الحفظ من آخر 4 سور متتالية مختلفة (+1: من البقرة إلى الناس | -1: من الناس إلى البقرة)
        int upVotes = 0, downVotes = 0;
        int checkCount = Math.Min(recentDistinctSurahs.Count - 1, 4);
        for (int i = 0; i < checkCount; i++)
        {
            int newer = recentDistinctSurahs[i];
            int older = recentDistinctSurahs[i + 1];
            int d = newer - older;
            if (d > 0 && d <= 5) upVotes++;
            else if (d < 0 && d >= -5) downVotes++;
        }

        int direction = upVotes > downVotes ? 1 : (downVotes > upVotes ? -1 : 0);
        return (prevSurah, prevVerse, direction, recitedSurahs);
    }

    private static void AccumulateHistoryRow(
        string? fieldsJson,
        ref int prevSurah,
        ref int prevVerse,
        HashSet<int> recitedSurahs,
        List<int> recentDistinctSurahs)
    {
        if (string.IsNullOrWhiteSpace(fieldsJson)) return;
        Dictionary<string, string>? fields;
        try { fields = JsonSerializer.Deserialize<Dictionary<string, string>>(fieldsJson); }
        catch { return; }

        if (fields != null && fields.TryGetValue("التسميع", out var tas) && !string.IsNullOrWhiteSpace(tas) && tas != "لم يُحدد")
        {
            var segs = QuranParser.ExtractVerseSegments(tas);
            if (segs.Count > 0)
            {
                var lastSeg = segs[^1];
                if (prevSurah < 0)
                {
                    prevSurah = lastSeg.SurahIndex;
                    prevVerse = lastSeg.EndVerse;
                }
                foreach (var sg in segs)
                    recitedSurahs.Add(sg.SurahIndex);
                if (recentDistinctSurahs.Count == 0 || recentDistinctSurahs[^1] != lastSeg.SurahIndex)
                    recentDistinctSurahs.Add(lastSeg.SurahIndex);
            }
            else
            {
                var parsed = QuranParser.ParseQuranEntry(tas, -1, 0, 0, false);
                if (parsed.LastSurahIndex >= 0)
                {
                    if (prevSurah < 0)
                    {
                        prevSurah = parsed.LastSurahIndex;
                        prevVerse = parsed.LastVerse;
                    }
                    recitedSurahs.Add(parsed.LastSurahIndex);
                    if (recentDistinctSurahs.Count == 0 || recentDistinctSurahs[^1] != parsed.LastSurahIndex)
                        recentDistinctSurahs.Add(parsed.LastSurahIndex);
                }
            }
        }
    }

    private void UpdateBatchHistory(string studentName, int detSurah, int detVerse, string cleanTasmee)
    {
        if (_batchHistoryCache == null || detSurah < 0) return;
        string comp = NormalizePersonCompact(studentName);
        if (string.IsNullOrEmpty(comp)) return;

        if (!_batchHistoryCache.TryGetValue(comp, out var h))
        {
            h = new BatchStudentHistory();
            _batchHistoryCache[comp] = h;
        }

        h.LastSurahIdx = detSurah;
        h.LastVerse = detVerse;
        h.RecitedSurahs.Add(detSurah);
        if (h.RecentDistinctSurahs.Count == 0 || h.RecentDistinctSurahs[^1] != detSurah)
            h.RecentDistinctSurahs.Add(detSurah);

        if (!string.IsNullOrWhiteSpace(cleanTasmee) && (cleanTasmee.Contains('+') || cleanTasmee.Contains("إلى") || cleanTasmee.Contains("الى")))
        {
            foreach (var sg in QuranParser.ExtractVerseSegments(cleanTasmee, detSurah, detVerse))
                h.RecitedSurahs.Add(sg.SurahIndex);
        }
    }

    public (int SurahIdx, int LastVerse) GetLastRecitationBeforeDate(string studentKey, string studentName, string beforeDateIso)
    {
        // يتوقف فوراً عند أول سجل تسميع صالح بدلاً من فحص عشرات السجلات
        using (var c = ReadableDatabase!.RawQuery(
            "SELECT FieldsJson FROM Attendance WHERE StudentKey = ? AND Status = 'حاضر' AND RecordDate < ? ORDER BY RecordDate DESC, Id DESC LIMIT 20",
            new[] { studentKey, beforeDateIso }))
        {
            while (c != null && c.MoveToNext())
            {
                var found = TryExtractLastFromJson(c.GetString(0));
                if (found.SurahIdx >= 0) return found;
            }
        }

        string targetComp = NormalizePersonCompact(studentName);
        if (!string.IsNullOrEmpty(targetComp))
        {
            using var c2 = ReadableDatabase!.RawQuery(
                "SELECT StudentName, FieldsJson FROM Attendance WHERE Status = 'حاضر' AND RecordDate < ? ORDER BY RecordDate DESC, Id DESC LIMIT 40",
                new[] { beforeDateIso });
            while (c2 != null && c2.MoveToNext())
            {
                if (NormalizePersonCompact(c2.GetString(0) ?? "") != targetComp) continue;
                var found = TryExtractLastFromJson(c2.GetString(1));
                if (found.SurahIdx >= 0) return found;
            }
        }

        return (-1, 0);
    }

    private static (int SurahIdx, int LastVerse) TryExtractLastFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (-1, 0);
        try
        {
            var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (fields != null && fields.TryGetValue("التسميع", out var tas) && !string.IsNullOrWhiteSpace(tas) && tas != "لم يُحدد")
            {
                var parsed = QuranParser.ParseQuranEntry(tas, -1, 0, 0, false);
                if (parsed.LastSurahIndex >= 0)
                    return (parsed.LastSurahIndex, parsed.LastVerse);
            }
        }
        catch { }
        return (-1, 0);
    }

    public void RecalculateStudentProgress(string studentKey, string studentName)
    {
        var latest = GetLastRecitationBeforeDate(studentKey, studentName, "9999-12-31");
        string targetComp = NormalizePersonCompact(studentName);
        var student = GetAllStudents().FirstOrDefault(s =>
            s.StudentKey == studentKey || NormalizePersonCompact(s.Name) == targetComp);

        if (student != null)
        {
            var v = new ContentValues();
            v.Put("LastSurahIndex", latest.SurahIdx);
            v.Put("LastVerse", latest.LastVerse);
            WritableDatabase!.Update("Students", v, "Id = ?", new[] { student.Id.ToString() });
        }
    }

    public int ReformatAllAttendanceRecords(Context ctx)
    {
        var prefs = ctx.GetSharedPreferences("HalaqaPrefs", FileCreationMode.Private);
        int formatStyle = GetRecitationFormatStyle(prefs);
        int printMode = GetRecitationPrintMode(prefs);
        string customTemplate = GetRecitationCustomTemplate(prefs);
        var formattedFields = GetFormattedQuranFields(prefs);
        bool overrideSheikh = prefs?.GetBoolean("OverrideSheikh", false) ?? false;
        string fixedSheikh = prefs?.GetString("FixedSheikhName", "")?.Trim() ?? "";

        var allRows = new List<AttendanceRecord>();
        using (var c = ReadableDatabase!.RawQuery(
            "SELECT StudentKey, StudentPhone, StudentName, Status, RecordDate, HijriDate, RecordTime, FieldsJson, RecitedVerses FROM Attendance ORDER BY RecordDate ASC, Id ASC",
            null))
        {
            while (c != null && c.MoveToNext())
            {
                string rd = c.GetString(4) ?? "";
                allRows.Add(new AttendanceRecord
                {
                    StudentKey = c.GetString(0) ?? "",
                    StudentPhone = c.GetString(1) ?? "",
                    StudentName = c.GetString(2) ?? "",
                    Status = c.GetString(3) ?? "حاضر",
                    RecordDate = rd,
                    HijriDate = c.IsNull(5) || string.IsNullOrEmpty(c.GetString(5)) ? ArabicHelper.ToHijriFromIso(rd) : c.GetString(5)!,
                    RecordTime = c.GetString(6) ?? "",
                    Fields = JsonSerializer.Deserialize<Dictionary<string, string>>(c.GetString(7) ?? "{}") ?? new(),
                    RecitedVerses = c.IsNull(8) ? 0 : c.GetInt(8)
                });
            }
        }

        int updated = 0;
        var wDb = WritableDatabase!;
        wDb.BeginTransaction();
        BeginBatchCache();
        try
        {
            var lastProgressByKey = new Dictionary<string, (int SurahIdx, int LastVerse)>();

            foreach (var rec in allRows)
            {
                var fields = new Dictionary<string, string>(rec.Fields);
                int verses = rec.RecitedVerses;

                if (rec.Status == "حاضر")
                {
                    lastProgressByKey.TryGetValue(rec.StudentKey, out var prev);
                    if (!lastProgressByKey.ContainsKey(rec.StudentKey)) prev = (-1, 0);

                    foreach (var qf in DefaultQuranFields)
                    {
                        if (!fields.TryGetValue(qf, out var rawVal) || string.IsNullOrWhiteSpace(rawVal) || rawVal == "لم يُحدد")
                            continue;

                        string cleanInput = QuranParser.StripTrailingSummaryTag(rawVal);
                        bool isTasmee = (qf == "التسميع");
                        var parsed = QuranParser.ParseQuranEntry(
                            cleanInput,
                            prev.SurahIdx,
                            prev.LastVerse,
                            formatStyle,
                            validateProgression: false,
                            printMode: printMode,
                            customTemplate: customTemplate);

                        if (formattedFields.Contains(qf))
                        {
                            string formatted = parsed.FormattedText;
                            if (qf == "المراجعة الفردية" || qf == "المراجعة الجماعية")
                            {
                                string tag = QuranParser.SummarizeSurahRangeText(cleanInput);
                                if (!string.IsNullOrEmpty(tag) && !formatted.Contains(tag))
                                    formatted = $"{formatted} [{tag}]";
                            }
                            fields[qf] = formatted;
                        }

                        if (isTasmee)
                        {
                            verses = parsed.VerseCount;
                            if (parsed.LastSurahIndex >= 0)
                                lastProgressByKey[rec.StudentKey] = (parsed.LastSurahIndex, parsed.LastVerse);
                        }
                    }
                }

                if (overrideSheikh && !string.IsNullOrWhiteSpace(fixedSheikh))
                    fields["شيخ الحلقة"] = fixedSheikh;

                SaveAttendanceRow(rec.StudentKey, rec.StudentPhone, rec.StudentName, rec.Status, rec.RecordDate, rec.HijriDate, rec.RecordTime, fields, verses);
                updated++;
            }

            wDb.SetTransactionSuccessful();
        }
        finally
        {
            EndBatchCache();
            wDb.EndTransaction();
        }

        foreach (var st in GetAllStudents())
        {
            try { RecalculateStudentProgress(st.StudentKey, st.Name); } catch { }
        }

        return updated;
    }

    public void DeleteStudent(int id, string phone, string name)
    {
        string key = MakeStudentKey(phone, name);
        var db = WritableDatabase!;
        db.Delete("Students", "Id = ?", new[] { id.ToString() });
        db.Delete("Attendance", "StudentKey = ?", new[] { key });
    }

    public void DeleteAttendanceForDate(string targetDate)
    {
        WritableDatabase!.Delete("Attendance", "RecordDate = ?", new[] { targetDate });
        foreach (var st in GetAllStudents())
            RecalculateStudentProgress(st.StudentKey, st.Name);
    }

    public bool AddDynamicField(string fieldKey)
    {
        string cleanKey = fieldKey.Replace(":", "").Replace("*", "").Replace("_", "").Trim();
        if (string.IsNullOrWhiteSpace(cleanKey)) return false;
        var values = new ContentValues();
        values.Put("FieldKey", cleanKey);
        return WritableDatabase!.InsertWithOnConflict("DynamicFields", null, values, Conflict.Ignore) != -1;
    }

    public void UpdateDynamicField(string oldKey, string newKey)
    {
        string cleanNew = newKey.Replace(":", "").Replace("*", "").Replace("_", "").Trim();
        if (string.IsNullOrWhiteSpace(cleanNew)) return;
        var v = new ContentValues();
        v.Put("FieldKey", cleanNew);
        WritableDatabase!.Update("DynamicFields", v, "FieldKey = ?", new[] { oldKey });
    }

    public void DeleteDynamicField(string fieldKey)
    {
        WritableDatabase!.Delete("DynamicFields", "FieldKey = ?", new[] { fieldKey });
    }

    private List<string> GetDynamicFieldsInternal()
    {
        var list = new List<string>();
        using var c = ReadableDatabase!.RawQuery("SELECT FieldKey FROM DynamicFields ORDER BY Id ASC", null);
        while (c != null && c.MoveToNext()) list.Add(c.GetString(0)!);
        return list;
    }

    public List<string> GetDynamicFields() => _batchFieldsCache ?? GetDynamicFieldsInternal();

    private List<StudentRecord> GetAllStudentsInternal()
    {
        var list = new List<StudentRecord>();
        using var c = ReadableDatabase!.RawQuery("SELECT Id, Phone, Name, Aliases, LastSurahIndex, LastVerse, AddedDate FROM Students ORDER BY Name ASC", null);
        while (c != null && c.MoveToNext())
        {
            list.Add(new StudentRecord
            {
                Id = c.GetInt(0),
                Phone = c.GetString(1) ?? "",
                Name = c.GetString(2) ?? "",
                Aliases = c.IsNull(3) ? "" : (c.GetString(3) ?? ""),
                LastSurahIndex = c.IsNull(4) ? -1 : c.GetInt(4),
                LastVerse = c.IsNull(5) ? 0 : c.GetInt(5),
                AddedDate = c.IsNull(6) ? "" : (c.GetString(6) ?? "")
            });
        }
        return list;
    }

    public List<StudentRecord> GetAllStudents() => _batchStudentsCache ?? GetAllStudentsInternal();

    public int AutoLinkStudentsWithContacts(Context ctx)
    {
        var contacts = ContactsHelper.LoadAllContacts(ctx);
        if (contacts.Count == 0) return 0;

        var students = GetAllStudents();
        int linked = 0;

        foreach (var st in students)
        {
            if (!string.IsNullOrEmpty(st.Phone)) continue;

            var match = contacts.FirstOrDefault(c =>
            {
                string cn = NormalizePersonName(c.Name);
                string cc = NormalizePersonCompact(c.Name);
                if (string.IsNullOrEmpty(cc)) return false;

                return st.GetAllKnownNames().Any(kn =>
                {
                    string stn = NormalizePersonName(kn);
                    string stc = NormalizePersonCompact(kn);
                    return cc == stc || cn.Contains(stn) || stn.Contains(cn);
                });
            });

            if (!string.IsNullOrEmpty(match.Phone))
            {
                UpdateStudent(st.Id, st.Phone, st.Name, match.Phone, st.Name);
                linked++;
            }
        }
        return linked;
    }

    public StudentRecord? FindMatchingStudent(Context ctx, string rawSender, string cardName, bool allowContactLookup = true)
    {
        var students = GetAllStudents();
        string senderPhone = ArabicHelper.CleanPhone(rawSender);
        if (allowContactLookup && senderPhone.Length < 7 && !string.IsNullOrWhiteSpace(rawSender))
            senderPhone = ContactsHelper.FindPhoneByContactName(ctx, rawSender) ?? "";
        string senderLast9 = ArabicHelper.Last9Digits(senderPhone);

        var phoneMatches = senderLast9.Length >= 7
            ? students.Where(s => ArabicHelper.Last9Digits(s.Phone) == senderLast9).ToList()
            : new List<StudentRecord>();

        bool hasCardName = !string.IsNullOrWhiteSpace(cardName) && !IsGroupTitleAsName(cardName);

        if (hasCardName)
        {
            var matchAmongSamePhone = MatchByNameInList(phoneMatches, cardName);
            if (matchAmongSamePhone != null) return matchAmongSamePhone;

            var firstNameOnSamePhone = MatchByFirstNameInList(phoneMatches, cardName);
            if (firstNameOnSamePhone != null) return firstNameOnSamePhone;

            var matchInAll = MatchByNameInList(students, cardName);
            if (matchInAll != null) return matchInAll;

            return null;
        }

        if (phoneMatches.Count == 1) return phoneMatches[0];
        if (!string.IsNullOrWhiteSpace(rawSender) && !IsGroupTitleAsName(rawSender))
            return MatchByNameInList(students, rawSender);

        return null;
    }

    private static StudentRecord? MatchByNameInList(List<StudentRecord> pool, string queryName)
    {
        if (pool.Count == 0) return null;
        string normQ = NormalizePersonName(queryName);
        string compQ = NormalizePersonCompact(queryName);
        if (string.IsNullOrEmpty(compQ)) return null;

        var exact = pool.FirstOrDefault(s =>
            s.GetAllKnownNames().Any(kn =>
            {
                string sn = NormalizePersonName(kn);
                string sc = NormalizePersonCompact(kn);
                return !string.IsNullOrEmpty(sc) &&
                       (sc == compQ || sn == normQ || sn.Contains(normQ) || normQ.Contains(sn));
            }));
        if (exact != null) return exact;

        var qWords = normQ.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        StudentRecord? best = null;
        int bestScore = 0;

        foreach (var s in pool)
        {
            foreach (var kn in s.GetAllKnownNames())
            {
                var sWords = NormalizePersonName(kn).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int hits = 0;
                foreach (var qw in qWords)
                {
                    if (sWords.Any(sw => sw == qw || (qw.Length >= 3 && ArabicHelper.Levenshtein(qw, sw) <= 1)))
                        hits++;
                }

                if (hits >= 2 || (qWords.Length == 1 && hits == 1 && qWords[0].Length >= 4))
                {
                    if (hits > bestScore) { bestScore = hits; best = s; }
                }
            }
        }
        return best;
    }

    private static StudentRecord? MatchByFirstNameInList(List<StudentRecord> pool, string queryName)
    {
        if (pool.Count == 0) return null;
        var qWords = NormalizePersonName(queryName).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (qWords.Length == 0) return null;
        string qFirst = qWords[0];

        var matches = pool.Where(s =>
            s.GetAllKnownNames().Any(kn =>
            {
                var sWords = NormalizePersonName(kn).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (sWords.Length == 0) return false;
                string sFirst = sWords[0];
                return sFirst == qFirst || (qFirst.Length >= 4 && ArabicHelper.Levenshtein(qFirst, sFirst) <= 1);
            })).ToList();

        return matches.Count == 1 ? matches[0] : null;
    }

    public static int ComputeRecordVerses(AttendanceRecord rec)
    {
        if (rec.RecitedVerses > 0) return rec.RecitedVerses;
        if (rec.Status == "حاضر" && rec.Fields.TryGetValue("التسميع", out var t) && !string.IsNullOrWhiteSpace(t) && t != "لم يُحدد")
            return QuranParser.ParseQuranEntry(t, -1, 0).VerseCount;
        return 0;
    }

    public static int ComputeUniqueVersesForRecords(IEnumerable<AttendanceRecord> records)
    {
        var tasmeeTexts = records
            .Where(r => r.Status == "حاضر")
            .OrderBy(r => r.RecordDate)
            .Select(r => r.Fields.TryGetValue("التسميع", out var t) ? t : "")
            .Where(t => !string.IsNullOrWhiteSpace(t) && t != "لم يُحدد");

        return QuranParser.CalculateUniqueVerseCount(tasmeeTexts);
    }

    private static List<string> ExtractMultipleDaysFromRaw(string? rawDay)
    {
        var days = new List<string>();
        if (string.IsNullOrWhiteSpace(rawDay)) return days;

        string norm = ArabicHelper.Normalize(rawDay);
        string[] tokens = Regex.Split(norm, @"[\s،,\-/]+|\bو\b");
        foreach (var tok in tokens)
        {
            string t = tok.Trim();
            if (t.StartsWith("و") && t.Length >= 4) t = t.Substring(1);
            int dow = ArabicHelper.ParseArabicDayOfWeek(t);
            if (dow != -1)
            {
                string dName = ArabicHelper.GetArabicDayName(dow);
                if (!days.Contains(dName)) days.Add(dName);
            }
        }
        return days;
    }

    private static (string Part1, string Part2, bool CanSplit) SplitTasmeeForTwoDays(string rawTasmee)
    {
        string clean = ArabicHelper.StripDecorations(rawTasmee);
        if (string.IsNullOrWhiteSpace(clean)) return ("", "", false);

        string norm = ArabicHelper.Normalize(clean);
        var mRange = Regex.Match(norm,
            @"^([\u0621-\u064A\s]{1,25}?)\s*\(?\s*(?:من\s*)?(?:ايه\s*|الايه\s*)?(\d{1,3})\s*(?:الي|الا|حتي|(?:[»«]\s*)+|(?:[><]\s*)+|-|–|—|~|:)\s*(?:ايه\s*|الايه\s*)?(\d{1,3})\s*\)?$");
        if (mRange.Success)
        {
            string sPart = mRange.Groups[1].Value.Trim();
            int v1 = int.Parse(mRange.Groups[2].Value, CultureInfo.InvariantCulture);
            int v2 = int.Parse(mRange.Groups[3].Value, CultureInfo.InvariantCulture);
            if (v1 > v2) (v1, v2) = (v2, v1);
            if (v2 - v1 >= 1)
            {
                int mid = v1 + (v2 - v1) / 2;
                return ($"{sPart} {v1} إلى {mid}", $"{sPart} {mid + 1} إلى {v2}", true);
            }
        }

        var parsed = QuranParser.ParseQuranEntry(clean, -1, 0, 0, false);
        var parts = parsed.FormattedText.Split(" + ", StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            int half = (int)Math.Ceiling(parts.Length / 2.0);
            string p1 = string.Join(" + ", parts.Take(half));
            string p2 = string.Join(" + ", parts.Skip(half));
            return (p1, p2, true);
        }

        return (clean, clean, false);
    }

    private static bool ContainsSurahsInTajweed(string? val)
    {
        if (string.IsNullOrWhiteSpace(val)) return false;
        if (QuranParser.ContainsOpenTaSurah(val)) return true;

        string norm = ArabicHelper.Normalize(val);
        if (Regex.IsMatch(norm, @"\bمن\s+(?:سوره|سورت)?\s*[\u0621-\u064A]{2,}\s+(?:الي|الا|حتي)\s+"))
            return true;

        var parsed = QuranParser.ParseQuranEntry(val, -1, 0, 0, false);
        return parsed.VerseCount > 0;
    }

    private bool IsSharedPhoneAuthorized(Context ctx, string rawSender, string cardName, StudentRecord? matchedTarget, bool allowContactLookup)
    {
        string senderPhone = ArabicHelper.CleanPhone(rawSender);
        if (allowContactLookup && senderPhone.Length < 7 && !string.IsNullOrWhiteSpace(rawSender))
            senderPhone = ContactsHelper.FindPhoneByContactName(ctx, rawSender) ?? "";

        string last9 = ArabicHelper.Last9Digits(senderPhone);
        if (last9.Length < 7 && matchedTarget != null)
            last9 = ArabicHelper.Last9Digits(matchedTarget.Phone);

        if (last9.Length < 7) return false;

        var samePhoneStudents = GetAllStudents()
            .Where(s => ArabicHelper.Last9Digits(s.Phone) == last9)
            .ToList();

        if (samePhoneStudents.Count < 2) return false;

        string cardComp = NormalizePersonCompact(cardName);
        if (matchedTarget != null && samePhoneStudents.Any(s => s.Id == matchedTarget.Id))
            return true;

        return samePhoneStudents.Any(s =>
            s.GetAllKnownNames().Any(kn => NormalizePersonCompact(kn) == cardComp));
    }

    public (string StudentName, string Status, string DateIso, string HijriDate, Dictionary<string, string> ProcessedFields)
        ProcessAndRecordCard(Context ctx, string rawSender, string messageText, DateTime? messageTimestamp = null,
                             string? forcedStatus = null, bool bypassReviewQueue = false, bool isFromChatExport = false)
    {
        string? status = forcedStatus ?? CardParser.DetectCardType(messageText);
        if (status == null) return ("", "", "", "", new());

        var prefs = ctx.GetSharedPreferences("HalaqaPrefs", FileCreationMode.Private);
        int formatStyle = GetRecitationFormatStyle(prefs);
        int printMode = GetRecitationPrintMode(prefs);
        string customTemplate = GetRecitationCustomTemplate(prefs);
        var formattedFields = GetFormattedQuranFields(prefs);
        bool allowFuzzyHeaders = prefs?.GetBoolean("DevFuzzyHeaders", false) ?? false;
        DateTime tsAnchor = messageTimestamp ?? DateTime.Now;

        var dynamicFields = GetDynamicFields();
        var extracted = CardParser.ParseMessage(messageText, dynamicFields, allowFuzzyHeaders);

        string cardName = extracted.ContainsKey("الاسم") ? CleanPersonDisplayName(extracted["الاسم"]) : "";
        if (IsGroupTitleAsName(cardName)) cardName = "";

        bool hasAnyContent = extracted.Any(kv =>
            kv.Key != "الاسم" && kv.Key != "اليوم" && kv.Key != "التاريخ" && kv.Key != "شيخ الحلقة" &&
            !string.IsNullOrWhiteSpace(kv.Value));

        if (string.IsNullOrWhiteSpace(cardName) && !hasAnyContent)
            return ("", "", "", "", new());

        var matched = FindMatchingStudent(ctx, rawSender, cardName, allowContactLookup: !isFromChatExport);

        if (!bypassReviewQueue && forcedStatus == null)
        {
            if (string.IsNullOrWhiteSpace(cardName) && matched == null)
            {
                AddIgnoredMessage(rawSender, messageText, tsAnchor, "⚠️ بطاقة بدون اسم طالب");
                return ("", "", "", "", new());
            }

            if (!isFromChatExport && extracted.TryGetValue("التاريخ", out var rawCardDate) &&
                ArabicHelper.IsCardDateOlderThanThreeDays(rawCardDate, tsAnchor))
            {
                AddIgnoredMessage(rawSender, messageText, tsAnchor, $"⚠️ تاريخ البطاقة ({rawCardDate}) أقدم من 3 أيام عن تاريخ الإرسال");
                return ("", "", "", "", new());
            }

            bool checkSenderMismatch = prefs?.GetBoolean("DevCheckSenderMismatch", false) ?? false;
            if (checkSenderMismatch && !string.IsNullOrWhiteSpace(rawSender) && !IsGroupTitleAsName(rawSender) && !string.IsNullOrWhiteSpace(cardName))
            {
                string senderClean = CleanPersonDisplayName(rawSender);
                var senderStudent = FindMatchingStudent(ctx, rawSender, "", allowContactLookup: !isFromChatExport);
                string senderCanonical = senderStudent?.Name ?? senderClean;
                string targetCanonical = matched?.Name ?? cardName;

                bool samePerson = NormalizePersonCompact(senderCanonical) == NormalizePersonCompact(targetCanonical);
                bool authorizedProxy = IsSenderAuthorizedForStudent(prefs, senderCanonical, targetCanonical) ||
                                       IsSenderAuthorizedForStudent(prefs, senderClean, targetCanonical);
                bool sharedPhoneMatch = IsSharedPhoneAuthorized(ctx, rawSender, cardName, matched, !isFromChatExport);

                if (!string.IsNullOrWhiteSpace(senderCanonical) && !samePerson && !authorizedProxy && !sharedPhoneMatch)
                {
                    AddIgnoredMessage(rawSender, messageText, tsAnchor, $"⚠️ اختلاف الاسم ({targetCanonical}) عن المرسل ({senderCanonical})");
                    return ("", "", "", "", new());
                }
            }

            var reqFields = GetRequiredFields(prefs);
            if (reqFields.Count > 0 && status == "حاضر")
            {
                var missing = reqFields.Where(rf =>
                    !extracted.TryGetValue(rf, out var v) || string.IsNullOrWhiteSpace(v)).ToList();
                if (missing.Count > 0)
                {
                    AddIgnoredMessage(rawSender, messageText, tsAnchor, $"⚠️ قسم إجباري ناقص: {string.Join("، ", missing)}");
                    return ("", "", "", "", new());
                }
            }

            if (extracted.TryGetValue("التجويد", out var tajVal) && ContainsSurahsInTajweed(tajVal))
            {
                AddIgnoredMessage(rawSender, messageText, tsAnchor, "⚠️ سور أو صيغة (سورت) داخل خانة التجويد");
                return ("", "", "", "", new());
            }

            if (status == "حاضر")
            {
                string[] qCheckFields = { "التسميع", "المراجعة الفردية", "المراجعة الجماعية" };
                foreach (var qcf in qCheckFields)
                {
                    if (extracted.TryGetValue(qcf, out var qVal) && !string.IsNullOrWhiteSpace(qVal) &&
                        QuranParser.IsUnrecognizedQuranFieldValue(qVal))
                    {
                        AddIgnoredMessage(rawSender, messageText, tsAnchor, $"⚠️ نص غير معروف في ({qcf}): {qVal}");
                        return ("", "", "", "", new());
                    }
                }
            }
        }

        string phoneValue;
        string displayName;
        int studentId = 0;

        if (matched != null)
        {
            studentId = matched.Id;
            phoneValue = matched.Phone;
            displayName = matched.Name;
        }
        else
        {
            string cPhone = ArabicHelper.CleanPhone(rawSender);
            if (!isFromChatExport && cPhone.Length < 7 && !string.IsNullOrWhiteSpace(rawSender))
                cPhone = ContactsHelper.FindPhoneByContactName(ctx, rawSender) ?? "";

            displayName = !string.IsNullOrWhiteSpace(cardName) ? cardName : CleanPersonDisplayName(rawSender);
            if (string.IsNullOrWhiteSpace(displayName) || IsGroupTitleAsName(displayName))
                return ("", "", "", "", new());
            phoneValue = cPhone;
        }

        string studentKey = MakeStudentKey(phoneValue, displayName);

        extracted.TryGetValue("اليوم", out string? rawDay);
        var multiDays = ExtractMultipleDaysFromRaw(rawDay);
        if (multiDays.Count == 2 && status == "حاضر")
        {
            extracted.TryGetValue("التسميع", out string? rawTas);
            var splitTas = SplitTasmeeForTwoDays(rawTas ?? "");
            if (!splitTas.CanSplit && !bypassReviewQueue && forcedStatus == null)
            {
                AddIgnoredMessage(rawSender, messageText, tsAnchor, "⚠️ بطاقة ليومين بسورة واحدة (تحتاج مراجعة)");
                return ("", "", "", "", new());
            }

            extracted.TryGetValue("التاريخ", out string? rawDatePair);
            var datePair = ArabicHelper.TryExtractTwoDatesFromRaw(rawDatePair);

            var fDay1 = new Dictionary<string, string>(extracted)
            {
                ["اليوم"] = multiDays[0],
                ["التاريخ"] = datePair.FoundPair ? datePair.Date1Raw : "",
                ["التسميع"] = splitTas.Part1
            };
            var fDay2 = new Dictionary<string, string>(extracted)
            {
                ["اليوم"] = multiDays[1],
                ["التاريخ"] = datePair.FoundPair ? datePair.Date2Raw : "",
                ["التسميع"] = splitTas.Part2
            };

            RecordSingleDayCard(ctx, prefs, studentId, studentKey, phoneValue, displayName, status, fDay1, tsAnchor, formatStyle, printMode, customTemplate, formattedFields, bypassReviewQueue, forcedStatus, rawSender, messageText, isFromChatExport);
            return RecordSingleDayCard(ctx, prefs, studentId, studentKey, phoneValue, displayName, status, fDay2, tsAnchor, formatStyle, printMode, customTemplate, formattedFields, bypassReviewQueue, forcedStatus, rawSender, messageText, isFromChatExport);
        }

        return RecordSingleDayCard(ctx, prefs, studentId, studentKey, phoneValue, displayName, status, extracted, tsAnchor, formatStyle, printMode, customTemplate, formattedFields, bypassReviewQueue, forcedStatus, rawSender, messageText, isFromChatExport);
    }

    private (string StudentName, string Status, string DateIso, string HijriDate, Dictionary<string, string> ProcessedFields)
        RecordSingleDayCard(Context ctx, ISharedPreferences? prefs, int studentId, string studentKey, string phoneValue,
                            string displayName, string status, Dictionary<string, string> extracted, DateTime tsAnchor,
                            int formatStyle, int printMode, string customTemplate, HashSet<string> formattedFields,
                            bool bypassReviewQueue, string? forcedStatus, string rawSender, string messageText,
                            bool isFromChatExport = false)
    {
        extracted.TryGetValue("التاريخ", out string? rawDate);
        extracted.TryGetValue("اليوم", out string? rawDay);
        var dateRes = ArabicHelper.ResolveSmartDateDetailed(rawDate, rawDay, tsAnchor);

        string gregIso = dateRes.HasDayDateMismatch ? tsAnchor.ToString("yyyy-MM-dd") : dateRes.GregIso;
        string hijriText = dateRes.HasDayDateMismatch ? ArabicHelper.ToHijriFull(tsAnchor) : dateRes.HijriText;
        string resolvedDayName = dateRes.HasDayDateMismatch ? ArabicHelper.GetArabicDayName(tsAnchor) : dateRes.DayName;

        if (dateRes.HasDayDateMismatch && !bypassReviewQueue && forcedStatus == null)
        {
            AddIgnoredMessage(rawSender, messageText, tsAnchor, $"⚠️ تعارض اليوم ({rawDay}) مع التاريخ ({rawDate}) — سُجّلت بتاريخ الإرسال");
        }

        var hist = GetStudentRecitationHistoryInfo(studentKey, displayName, gregIso);
        int prevSurah = hist.PrevSurahIdx;
        int prevVerse = hist.PrevLastVerse;

        int recitedVerses = 0;
        var warningParts = new List<string>();
        bool checkSurahSequence = prefs?.GetBoolean("DevCheckSurahSequence", true) ?? true;

        foreach (var qf in DefaultQuranFields)
        {
            if (extracted.TryGetValue(qf, out string? rawVal) && !string.IsNullOrWhiteSpace(rawVal))
            {
                string cleanVal = QuranParser.StripTrailingSummaryTag(rawVal);
                bool isTasmee = (qf == "التسميع");
                var (formatted, detSurah, detVerse, vCount, warn) = QuranParser.ParseQuranEntry(
                    cleanVal,
                    prevSurah,
                    prevVerse,
                    formatStyle,
                    validateProgression: isTasmee,
                    printMode: printMode,
                    customTemplate: customTemplate);

                bool checkSurahJump = prefs?.GetBoolean("DevCheckSurahJump", false) ?? false;
                if (isTasmee && checkSurahJump && !bypassReviewQueue && forcedStatus == null &&
                    prevSurah >= 0 && detSurah >= 0 && Math.Abs(detSurah - prevSurah) > 5)
                {
                    AddIgnoredMessage(rawSender, messageText, tsAnchor,
                        $"⚠️ قفزة كبيرة في السور ({QuranParser.Surahs[prevSurah]} ← {QuranParser.Surahs[detSurah]})");
                    return ("", "", "", "", new());
                }

                if (formattedFields.Contains(qf))
                {
                    if (qf == "المراجعة الفردية" || qf == "المراجعة الجماعية")
                    {
                        string summaryTag = QuranParser.SummarizeSurahRangeText(cleanVal);
                        if (!string.IsNullOrEmpty(summaryTag) && !formatted.Contains(summaryTag))
                            formatted = $"{formatted} [{summaryTag}]";
                    }
                    extracted[qf] = formatted;
                }

                if (isTasmee)
                {
                    recitedVerses = vCount;
                    if (!string.IsNullOrWhiteSpace(warn))
                        warningParts.Add(warn);

                    if (checkSurahSequence && prevSurah >= 0 && detSurah >= 0)
                    {
                        var segsToday = QuranParser.ExtractVerseSegments(cleanVal, prevSurah, prevVerse);
                        int firstSurahToday = segsToday.Count > 0 ? segsToday[0].SurahIndex : detSurah;
                        if (firstSurahToday != prevSurah)
                        {
                            string crossWarn = QuranParser.ValidateCrossSurahProgression(
                                firstSurahToday,
                                prevSurah,
                                prevVerse,
                                hist.InferredDirection,
                                hist.RecitedSurahs);
                            if (!string.IsNullOrWhiteSpace(crossWarn))
                                warningParts.Add(crossWarn);
                        }
                    }

                    if (detSurah >= 0)
                        UpdateBatchHistory(displayName, detSurah, detVerse, cleanVal);
                }
            }
        }

        string recitationWarning = string.Join("\n", warningParts.Where(w => !string.IsNullOrWhiteSpace(w)));

        bool overrideSheikh = prefs?.GetBoolean("OverrideSheikh", false) ?? false;
        string fixedSheikh = prefs?.GetString("FixedSheikhName", "")?.Trim() ?? "";
        if (overrideSheikh && !string.IsNullOrWhiteSpace(fixedSheikh))
            extracted["شيخ الحلقة"] = fixedSheikh;

        if (status == "حاضر")
            extracted["السبب"] = "";

        if (!string.IsNullOrWhiteSpace(recitationWarning))
            extracted[WarningFieldKey] = recitationWarning;
        else
            extracted.Remove(WarningFieldKey);

        extracted["التاريخ"] = $"{gregIso} ({hijriText})";
        extracted["اليوم"] = resolvedDayName;
        extracted["الاسم"] = displayName;

        string recordTime = tsAnchor.ToString("HH:mm");

        var existingToday = GetAttendanceByDate(gregIso).Values
            .FirstOrDefault(r => NormalizePersonCompact(r.StudentName) == NormalizePersonCompact(displayName));
        if (existingToday != null)
        {
            studentKey = existingToday.StudentKey;
            if (string.IsNullOrEmpty(phoneValue)) phoneValue = existingToday.StudentPhone;
            if (!string.IsNullOrEmpty(existingToday.RecordTime)) recordTime = existingToday.RecordTime;

            if (existingToday.Status == status)
            {
                foreach (var oldKv in existingToday.Fields)
                {
                    if (oldKv.Key == WarningFieldKey) continue;
                    if (!string.IsNullOrWhiteSpace(oldKv.Value) && oldKv.Value != "لم يُحدد" &&
                        (!extracted.TryGetValue(oldKv.Key, out var newVal) || string.IsNullOrWhiteSpace(newVal)))
                    {
                        extracted[oldKv.Key] = oldKv.Value;
                    }
                }
                if (recitedVerses == 0 && existingToday.RecitedVerses > 0)
                    recitedVerses = existingToday.RecitedVerses;
            }
        }

        SaveAttendanceRow(studentKey, phoneValue, displayName, status, gregIso, hijriText, recordTime, extracted, recitedVerses);
        if (!isFromChatExport)
            RecalculateStudentProgress(studentKey, displayName);
        return (displayName, status, gregIso, hijriText, extracted);
    }

    public void SaveAttendanceRow(string studentKey, string phone, string name, string status,
        string dateIso, string hijriDate, string timeStr, Dictionary<string, string> fields, int recitedVerses = 0)
    {
        if (status == "حاضر") fields["السبب"] = "";

        var values = new ContentValues();
        values.Put("StudentKey", studentKey);
        values.Put("StudentPhone", phone);
        values.Put("StudentName", name);
        values.Put("Status", status);
        values.Put("RecordDate", dateIso);
        values.Put("HijriDate", hijriDate);
        values.Put("RecordTime", timeStr);
        values.Put("FieldsJson", JsonSerializer.Serialize(fields));
        values.Put("RecitedVerses", recitedVerses);

        WritableDatabase!.InsertWithOnConflict("Attendance", null, values, Conflict.Replace);

        if (_batchAttendanceByDateCache != null)
        {
            if (!_batchAttendanceByDateCache.TryGetValue(dateIso, out var dayMap))
            {
                dayMap = new Dictionary<string, AttendanceRecord>();
                _batchAttendanceByDateCache[dateIso] = dayMap;
            }
            dayMap[studentKey] = new AttendanceRecord
            {
                StudentKey = studentKey,
                StudentPhone = phone,
                StudentName = name,
                Status = status,
                RecordDate = dateIso,
                HijriDate = hijriDate,
                RecordTime = timeStr,
                RecitedVerses = recitedVerses,
                Fields = new Dictionary<string, string>(fields)
            };
        }
    }

    public void ManualUpdateAttendance(string studentKey, string phone, string name, string targetDate,
        string newStatus, Dictionary<string, string> customFields)
    {
        if (newStatus == "غائب" && (!customFields.TryGetValue("السبب", out var absReason) || string.IsNullOrWhiteSpace(absReason)))
        {
            WritableDatabase!.Delete("Attendance", "StudentKey = ? AND RecordDate = ?", new[] { studentKey, targetDate });
            RecalculateStudentProgress(studentKey, name);
            return;
        }

        string hijri = ArabicHelper.ToHijriFromIso(targetDate);
        customFields["الاسم"] = name;
        customFields["التاريخ"] = $"{targetDate} ({hijri})";
        customFields.Remove(WarningFieldKey);
        if (newStatus == "حاضر") customFields["السبب"] = "";

        int verses = 0;
        if (newStatus == "حاضر" && customFields.TryGetValue("التسميع", out var t) && !string.IsNullOrWhiteSpace(t))
            verses = QuranParser.ParseQuranEntry(t, -1, 0).VerseCount;

        SaveAttendanceRow(studentKey, phone, name, newStatus, targetDate, hijri, DateTime.Now.ToString("HH:mm"), customFields, verses);
        RecalculateStudentProgress(studentKey, name);
    }

    public Dictionary<string, AttendanceRecord> GetAttendanceByDate(string targetDate)
    {
        if (_batchAttendanceByDateCache != null && _batchAttendanceByDateCache.TryGetValue(targetDate, out var cachedDay))
            return cachedDay;

        var result = new Dictionary<string, AttendanceRecord>();
        using var c = ReadableDatabase!.RawQuery(
            "SELECT StudentKey, StudentPhone, StudentName, Status, RecordDate, HijriDate, RecordTime, FieldsJson, RecitedVerses FROM Attendance WHERE RecordDate = ?",
            new[] { targetDate });

        while (c != null && c.MoveToNext())
        {
            string key = c.GetString(0)!;
            var rec = new AttendanceRecord
            {
                StudentKey = key,
                StudentPhone = c.GetString(1) ?? "",
                StudentName = c.GetString(2) ?? "",
                Status = c.GetString(3) ?? "حاضر",
                RecordDate = c.GetString(4) ?? targetDate,
                HijriDate = c.IsNull(5) || string.IsNullOrEmpty(c.GetString(5)) ? ArabicHelper.ToHijriFromIso(targetDate) : c.GetString(5)!,
                RecordTime = c.GetString(6) ?? "",
                Fields = JsonSerializer.Deserialize<Dictionary<string, string>>(c.GetString(7) ?? "{}") ?? new(),
                RecitedVerses = c.IsNull(8) ? 0 : c.GetInt(8)
            };
            result[key] = rec;
        }

        if (_batchAttendanceByDateCache != null)
            _batchAttendanceByDateCache[targetDate] = result;

        return result;
    }

    public List<AttendanceRecord> GetStudentAttendanceHistory(string studentKey, int limit = 60)
    {
        var list = new List<AttendanceRecord>();
        using var c = ReadableDatabase!.RawQuery(
            "SELECT StudentKey, StudentPhone, StudentName, Status, RecordDate, HijriDate, RecordTime, FieldsJson, RecitedVerses FROM Attendance WHERE StudentKey = ? ORDER BY RecordDate DESC LIMIT ?",
            new[] { studentKey, limit.ToString() });

        while (c != null && c.MoveToNext())
        {
            string rd = c.GetString(4) ?? "";
            list.Add(new AttendanceRecord
            {
                StudentKey = c.GetString(0)!,
                StudentPhone = c.GetString(1) ?? "",
                StudentName = c.GetString(2) ?? "",
                Status = c.GetString(3) ?? "حاضر",
                RecordDate = rd,
                HijriDate = c.IsNull(5) || string.IsNullOrEmpty(c.GetString(5)) ? ArabicHelper.ToHijriFromIso(rd) : c.GetString(5)!,
                RecordTime = c.GetString(6) ?? "",
                Fields = JsonSerializer.Deserialize<Dictionary<string, string>>(c.GetString(7) ?? "{}") ?? new(),
                RecitedVerses = c.IsNull(8) ? 0 : c.GetInt(8)
            });
        }
        return list;
    }

    public List<AttendanceRecord> GetStudentAttendanceInRange(StudentRecord student, string startDate, string endDate)
    {
        string targetKey = student.StudentKey;
        string targetComp = NormalizePersonCompact(student.Name);
        var aliasComps = student.GetAllKnownNames().Select(NormalizePersonCompact).ToHashSet();

        var list = new List<AttendanceRecord>();
        using var c = ReadableDatabase!.RawQuery(
            "SELECT StudentKey, StudentPhone, StudentName, Status, RecordDate, HijriDate, RecordTime, FieldsJson, RecitedVerses FROM Attendance WHERE RecordDate >= ? AND RecordDate <= ? ORDER BY RecordDate ASC",
            new[] { startDate, endDate });

        while (c != null && c.MoveToNext())
        {
            string rKey = c.GetString(0) ?? "";
            string rName = c.GetString(2) ?? "";
            string rComp = NormalizePersonCompact(rName);

            if (rKey != targetKey && rComp != targetComp && !aliasComps.Contains(rComp))
                continue;

            string rd = c.GetString(4) ?? "";
            list.Add(new AttendanceRecord
            {
                StudentKey = rKey,
                StudentPhone = c.GetString(1) ?? "",
                StudentName = rName,
                Status = c.GetString(3) ?? "حاضر",
                RecordDate = rd,
                HijriDate = c.IsNull(5) || string.IsNullOrEmpty(c.GetString(5)) ? ArabicHelper.ToHijriFromIso(rd) : c.GetString(5)!,
                RecordTime = c.GetString(6) ?? "",
                Fields = JsonSerializer.Deserialize<Dictionary<string, string>>(c.GetString(7) ?? "{}") ?? new(),
                RecitedVerses = c.IsNull(8) ? 0 : c.GetInt(8)
            });
        }
        return list;
    }

    public string GetStudentFirstAttendanceDate(StudentRecord student)
    {
        string targetKey = student.StudentKey;
        using var c = ReadableDatabase!.RawQuery(
            "SELECT MIN(RecordDate) FROM Attendance WHERE StudentKey = ?",
            new[] { targetKey });
        if (c != null && c.MoveToFirst() && !c.IsNull(0))
            return c.GetString(0) ?? "";
        return "";
    }

    public Dictionary<string, string> GetAllStudentsFirstAttendanceDates()
    {
        var map = new Dictionary<string, string>();
        using var c = ReadableDatabase!.RawQuery(
            "SELECT StudentKey, MIN(RecordDate) FROM Attendance GROUP BY StudentKey",
            null);
        while (c != null && c.MoveToNext())
        {
            string key = c.GetString(0) ?? "";
            string minDate = c.IsNull(1) ? "" : (c.GetString(1) ?? "");
            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(minDate))
                map[key] = minDate;
        }
        return map;
    }

    public List<string> GetActiveDatesInRange(string startDate, string endDate, HashSet<int>? offDays = null, ISharedPreferences? prefs = null)
    {
        var dates = new List<string>();
        using var c = ReadableDatabase!.RawQuery(
            "SELECT DISTINCT RecordDate FROM Attendance WHERE RecordDate >= ? AND RecordDate <= ? ORDER BY RecordDate ASC",
            new[] { startDate, endDate });
        while (c != null && c.MoveToNext())
        {
            string d = c.GetString(0)!;
            if (!IsOffDay(d, offDays ?? new HashSet<int>(), prefs))
                dates.Add(d);
        }
        return dates;
    }

    public List<string> GetAllActiveDatesDescending(HashSet<int>? offDays = null, ISharedPreferences? prefs = null, int limit = 120)
    {
        var dates = new List<string>();
        using var c = ReadableDatabase!.RawQuery(
            "SELECT DISTINCT RecordDate FROM Attendance ORDER BY RecordDate DESC LIMIT ?",
            new[] { (limit * 2).ToString() });
        while (c != null && c.MoveToNext())
        {
            string d = c.GetString(0)!;
            if (!IsOffDay(d, offDays ?? new HashSet<int>(), prefs))
            {
                dates.Add(d);
                if (dates.Count >= limit) break;
            }
        }
        return dates;
    }

    public Dictionary<string, int> ComputeConsecutiveAbsencesUpTo(string targetDate, List<StudentRecord> students, HashSet<int> offDays, ISharedPreferences? prefs = null)
    {
        var result = new Dictionary<string, int>();
        var recentDates = new List<string>();
        using (var c = ReadableDatabase!.RawQuery(
            "SELECT DISTINCT RecordDate FROM Attendance WHERE RecordDate <= ? ORDER BY RecordDate DESC LIMIT 15",
            new[] { targetDate }))
        {
            while (c != null && c.MoveToNext())
            {
                string d = c.GetString(0)!;
                if (!IsOffDay(d, offDays, prefs)) recentDates.Add(d);
            }
        }

        if (recentDates.Count < 2) return result;

        int absenceMode = GetAbsenceStartMode(prefs);
        var firstDatesMap = absenceMode > 0 ? GetAllStudentsFirstAttendanceDates() : new Dictionary<string, string>();
        var dayMaps = recentDates.ToDictionary(d => d, d => GetAttendanceByDate(d));

        foreach (var st in students)
        {
            firstDatesMap.TryGetValue(st.StudentKey, out var firstAtt);
            string effStart = ResolveStudentEffectiveStartDate(st, firstAtt, absenceMode);

            int streak = 0;
            foreach (var d in recentDates)
            {
                if (!string.IsNullOrEmpty(effStart) && string.CompareOrdinal(d, effStart) < 0)
                    break;
                if (dayMaps[d].TryGetValue(st.StudentKey, out var rec) && (rec.Status == "حاضر" || rec.Status == "مستأذن"))
                    break;
                streak++;
            }
            if (streak >= 2) result[st.StudentKey] = streak;
        }
        return result;
    }

    public int ComputeConsecutiveAbsenceForStudent(StudentRecord st, string upToDate, HashSet<int> offDays, ISharedPreferences? prefs = null)
    {
        var map = ComputeConsecutiveAbsencesUpTo(upToDate, new List<StudentRecord> { st }, offDays, prefs);
        return map.TryGetValue(st.StudentKey, out var streak) ? streak : 0;
    }

    public byte[] ExportRawDatabaseBytes()
    {
        var db = WritableDatabase!;
        try
        {
            using var c = db.RawQuery("PRAGMA wal_checkpoint(TRUNCATE)", null);
            c?.MoveToFirst();
        }
        catch { }

        string dbPath = db.Path!;
        return File.ReadAllBytes(dbPath);
    }

    public bool RestoreRawDatabaseBytes(byte[] data)
    {
        if (data.Length < 16 || Encoding.ASCII.GetString(data, 0, 15) != "SQLite format 3")
            return false;
        string dbPath = WritableDatabase!.Path!;
        Close();
        try { if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal"); } catch { }
        try { if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm"); } catch { }
        File.WriteAllBytes(dbPath, data);
        return true;
    }
}

// ============================================================
// 5. أداة جهات الاتصال
// ============================================================
public static class ContactsHelper
{
    public static bool HasPermission(Context ctx) =>
        ctx.CheckSelfPermission(Android.Manifest.Permission.ReadContacts) == Permission.Granted;

    public static List<(string Name, string Phone)> LoadAllContacts(Context ctx)
    {
        var map = new Dictionary<string, (string Name, string Phone)>();
        if (!HasPermission(ctx)) return new();

        try
        {
            using var cursor = ctx.ContentResolver?.Query(
                ContactsContract.CommonDataKinds.Phone.ContentUri!,
                new[] { "display_name", "data1" },
                null, null, "display_name ASC");

            while (cursor != null && cursor.MoveToNext())
            {
                string name = AppDatabase.CleanPersonDisplayName(cursor.GetString(0));
                string cleanPhone = ArabicHelper.CleanPhone(cursor.GetString(1));
                string key = ArabicHelper.Last9Digits(cleanPhone);

                if (!string.IsNullOrWhiteSpace(name) && key.Length >= 7 && !map.ContainsKey(key))
                    map[key] = (name, cleanPhone);
            }
        }
        catch { }

        return map.Values.OrderBy(x => x.Name).ToList();
    }

    private static readonly object ContactsCacheLock = new();
    private static Dictionary<string, string>? _normNameToPhoneCache;
    private static long _contactsCacheLoadedMs = 0;

    public static string? FindPhoneByContactName(Context ctx, string contactName)
    {
        if (!HasPermission(ctx) || string.IsNullOrWhiteSpace(contactName)) return null;
        string targetNorm = AppDatabase.NormalizePersonName(contactName);
        if (string.IsNullOrEmpty(targetNorm)) return null;

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Dictionary<string, string> cache;
        lock (ContactsCacheLock)
        {
            if (_normNameToPhoneCache == null || (nowMs - _contactsCacheLoadedMs) > 5 * 60 * 1000L)
            {
                var fresh = new Dictionary<string, string>();
                try
                {
                    using var cursor = ctx.ContentResolver?.Query(
                        ContactsContract.CommonDataKinds.Phone.ContentUri!,
                        new[] { "display_name", "data1" },
                        null, null, null);

                    while (cursor != null && cursor.MoveToNext())
                    {
                        string norm = AppDatabase.NormalizePersonName(cursor.GetString(0));
                        string phone = ArabicHelper.CleanPhone(cursor.GetString(1));
                        if (!string.IsNullOrEmpty(norm) && phone.Length >= 7 && !fresh.ContainsKey(norm))
                            fresh[norm] = phone;
                    }
                }
                catch { }
                _normNameToPhoneCache = fresh;
                _contactsCacheLoadedMs = nowMs;
            }
            cache = _normNameToPhoneCache;
        }

        return cache.TryGetValue(targetNorm, out var found) ? found : null;
    }
}
