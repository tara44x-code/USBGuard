using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace USBGuard
{
    // =====================================================================
    //  قاعدة الفايروسات (مثل Smadav): بصمات تتحدث اونلاين من GitHub
    //  signatures/db.json  →  { version, updated, names{}, markers{}, hashes{} }
    // =====================================================================
    public static class SignatureDb
    {
        static string Url => $"https://raw.githubusercontent.com/{SystemTools.GitHubUser}/{SystemTools.GitHubRepo}/main/signatures/db.json";
        static string DbFile => Path.Combine(Settings.DataDir, "db.json");
        static string LearnedFile => Path.Combine(Settings.DataDir, "learned.json");

        static readonly object Lock = new object();
        static Dictionary<string, string> _names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static List<(byte[][] pats, string text, string threat)> _markers = new List<(byte[][], string, string)>();
        static Dictionary<string, string> _hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static Dictionary<long, List<string>> _learnedSizes = new Dictionary<long, List<string>>();
        static bool _loaded;

        public static int Version { get; private set; }
        public static int Count { get { Ensure(); lock (Lock) return _names.Count + _markers.Count + _hashes.Count; } }

        static readonly string[] Exec = { ".exe", ".scr", ".com", ".pif", ".dll", ".sys", ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".hta", ".lnk" };

        static void Ensure() { if (!_loaded) Load(); }

        public static void Load()
        {
            lock (Lock)
            {
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var markers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var sizes = new Dictionary<long, List<string>>();

                // مدمجة بالبرنامج (حتى بدون انترنت)
                names["thumbs.com"] = KnownMalware.BlueFantasy;
                foreach (var m in new[] { "81u3f4nt45y", "Surabaya in my birthday", "send message from your computer" })
                    markers[m] = KnownMalware.BlueFantasy;
                Version = 0;

                Merge(DbFile, names, markers, hashes, null, isMain: true);
                Merge(LearnedFile, names, markers, hashes, sizes, isMain: false);

                _names = names;
                _markers = markers.Select(kv => (new[] { Encoding.ASCII.GetBytes(kv.Key), Encoding.Unicode.GetBytes(kv.Key) }, kv.Key, kv.Value)).ToList();
                _hashes = hashes;
                _learnedSizes = sizes;
                _loaded = true;
            }
        }

        static void Merge(string file, Dictionary<string, string> names, Dictionary<string, string> markers,
                          Dictionary<string, string> hashes, Dictionary<long, List<string>> sizes, bool isMain)
        {
            try
            {
                if (!File.Exists(file)) return;
                var root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                    .Deserialize<Dictionary<string, object>>(File.ReadAllText(file, Encoding.UTF8));
                if (isMain && root.TryGetValue("version", out var v)) Version = Convert.ToInt32(v);
                void Section(string key, Dictionary<string, string> into)
                {
                    if (root.TryGetValue(key, out var o) && o is Dictionary<string, object> d)
                        foreach (var kv in d) if (!string.IsNullOrWhiteSpace(kv.Key)) into[kv.Key.Trim()] = kv.Value as string ?? "Malware";
                }
                Section("names", names);
                Section("markers", markers);
                Section("hashes", hashes);
                if (sizes != null && root.TryGetValue("sizes", out var so) && so is Dictionary<string, object> sd)
                    foreach (var kv in sd)
                        if (long.TryParse(kv.Value?.ToString(), out var len))
                        {
                            if (!sizes.TryGetValue(len, out var l)) sizes[len] = l = new List<string>();
                            l.Add(kv.Key.ToLowerInvariant());
                        }
            }
            catch (Exception ex) { Settings.Log("قاعدة الفايروسات: خطأ بالقراءة " + ex.Message); }
        }

        /// <summary>يحدّث القاعدة من GitHub. يرجع عدد البصمات او -1 اذا فشل</summary>
        public static async Task<int> UpdateAsync()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using var wc = new WebClient { Encoding = Encoding.UTF8 };
                wc.Headers[HttpRequestHeader.UserAgent] = "USBGuard";
                wc.Headers[HttpRequestHeader.CacheControl] = "no-cache";
                var json = await wc.DownloadStringTaskAsync(Url + "?t=" + DateTime.UtcNow.Ticks);
                // نتأكد انه JSON سليم قبل ما نحفظه
                var test = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json);
                if (test == null || !test.ContainsKey("version")) return -1;
                File.WriteAllText(DbFile, json, Encoding.UTF8);
                Settings.DbUpdated = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                Load();
                Settings.Log($"قاعدة الفايروسات: تحديث v{Version} ({Count} بصمة)");
                return Count;
            }
            catch (Exception ex)
            {
                Settings.Log("قاعدة الفايروسات: فشل التحديث " + ex.Message);
                return -1;
            }
        }

        public static string Sha256(string path)
        {
            using var sha = SHA256.Create();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>اسم التهديد اذا الملف موجود بالقاعدة، او null</summary>
        public static string Check(string path)
        {
            Ensure();
            try
            {
                var name = Path.GetFileName(path);
                lock (Lock) if (_names.TryGetValue(name, out var t)) return t;

                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (!Exec.Contains(ext)) return null;
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length < 16) return null;

                // بصمات نصية (ملفات تنفيذية وسكربتات صغيرة بس)
                bool markerType = ext != ".dll" && ext != ".sys" && ext != ".lnk";
                if (markerType && fi.Length <= 3 * 1024 * 1024 && _markers.Count > 0)
                {
                    var data = File.ReadAllBytes(path);
                    foreach (var (pats, _, threat) in _markers)
                        if (pats.Any(p => IndexOf(data, p) >= 0)) return threat;
                }

                // بصمات SHA256 (القاعدة + الي علّمها المستخدم)
                bool needHash = _hashes.Count > 0 && fi.Length <= 20 * 1024 * 1024;
                if (needHash)
                {
                    var h = Sha256(path);
                    lock (Lock) if (_hashes.TryGetValue(h, out var t)) return t;
                }
            }
            catch { }
            return null;
        }

        public static bool HasMarker(string path)
        {
            var t = Check(path);
            return t != null && !string.Equals(Path.GetFileName(path), "thumbs.com", StringComparison.OrdinalIgnoreCase);
        }

        public static bool TextHasMarker(string s)
        {
            Ensure();
            if (string.IsNullOrEmpty(s)) return false;
            lock (Lock) return _markers.Any(m => s.IndexOf(m.text, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public static bool IsBadName(string path)
        {
            Ensure();
            lock (Lock) return _names.ContainsKey(Path.GetFileName(path ?? ""));
        }

        // ------------------------------------------------------------------
        //  تعليم البرنامج فايروس جديد (One-Virus By-User)
        // ------------------------------------------------------------------
        public static string Learn(string path, string threat)
        {
            var hash = Sha256(path);
            var len = new FileInfo(path).Length;
            lock (Lock)
            {
                Dictionary<string, object> root;
                try
                {
                    root = File.Exists(LearnedFile)
                        ? new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(LearnedFile, Encoding.UTF8))
                        : new Dictionary<string, object>();
                }
                catch { root = new Dictionary<string, object>(); }
                var hashes = root.TryGetValue("hashes", out var h) && h is Dictionary<string, object> hd ? hd : new Dictionary<string, object>();
                var sizes = root.TryGetValue("sizes", out var s) && s is Dictionary<string, object> sd ? sd : new Dictionary<string, object>();
                hashes[hash] = threat;
                sizes[hash] = len;
                root["hashes"] = hashes;
                root["sizes"] = sizes;
                File.WriteAllText(LearnedFile, new JavaScriptSerializer().Serialize(root), Encoding.UTF8);
            }
            Load();
            Settings.Log($"تعليم فايروس: {threat} = {hash}");
            return hash;
        }

        /// <summary>يدوّر على نسخ فايروس (بالحجم ثم البصمة) بكل الاقراص</summary>
        public static int HuntCopies(string hash, long size, string threat, IProgress<string> progress, CancellationToken ct)
        {
            int found = 0; long checkedFiles = 0;
            int last = Environment.TickCount;
            foreach (var d in DriveInfo.GetDrives())
            {
                try { if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable)) continue; }
                catch { continue; }
                var stack = new Stack<DirectoryInfo>();
                stack.Push(d.RootDirectory);
                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var dir = stack.Pop();
                    if (dir.FullName.StartsWith(Settings.DataDir, StringComparison.OrdinalIgnoreCase)) continue;
                    FileSystemInfo[] items;
                    try { items = dir.GetFileSystemInfos(); } catch { continue; }
                    foreach (var i in items)
                    {
                        if (i is DirectoryInfo sub) { if ((sub.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(sub); continue; }
                        checkedFiles++;
                        if (Environment.TickCount - last > 400) { last = Environment.TickCount; progress?.Report($"{d.Name}  {checkedFiles:N0}"); }
                        if (!(i is FileInfo fi) || fi.Length != size) continue;
                        try
                        {
                            if (Sha256(fi.FullName) == hash && Scanner.Remove(fi.FullName, threat, "PC")) found++;
                        }
                        catch { }
                    }
                }
            }
            return found;
        }

        static int IndexOf(byte[] data, byte[] p)
        {
            int last = data.Length - p.Length;
            for (int i = 0; i <= last; i++)
            {
                if (data[i] != p[0]) continue;
                int j = 1;
                while (j < p.Length && data[i + j] == p[j]) j++;
                if (j == p.Length) return i;
            }
            return -1;
        }
    }

    // =====================================================================
    //  الكشف الذكي (Heuristic): شكل الفايروس حتى لو ما بالقاعدة
    // =====================================================================
    public static class Heuristics
    {
        static readonly Regex DoubleExt = new Regex(
            @"\.(jpe?g|png|gif|bmp|pdf|docx?|xlsx?|pptx?|txt|mp3|mp4|avi|mkv|wav|zip|rar|7z)[\s_.]*\.(exe|scr|pif|com|bat|cmd|vbs|vbe|js|jse|wsf|hta)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly string[] Exec = { ".exe", ".scr", ".pif", ".com" };
        static readonly byte[] Vb6 = Encoding.ASCII.GetBytes("MSVBVM60.DLL");

        /// <summary>سبب الكشف او null. strict = للهارد (اصعب) ، غير ذلك للفلاشات</summary>
        public static string Evaluate(string path, bool onUsb)
        {
            try
            {
                var name = Path.GetFileName(path);
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (DoubleExt.IsMatch(name)) return L.T("heur_double");
                if (!Exec.Contains(ext)) return null;

                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length > 8 * 1024 * 1024) return null;
                int score = 0;
                var why = new List<string>();

                if (LooksLikeFolderIcon(path)) { score += 3; why.Add(L.T("heur_folder_icon")); }
                var a = fi.Attributes;
                if ((a & FileAttributes.Hidden) != 0 && (a & FileAttributes.System) != 0) { score += 2; why.Add(L.T("heur_hidden")); }
                else if ((a & FileAttributes.Hidden) != 0) { score += 1; why.Add(L.T("heur_hidden")); }
                if (fi.Length < 400 * 1024 && ContainsBytes(path, Vb6)) { score += 1; why.Add("VB6"); }
                if (onUsb && fi.Length < 600 * 1024) score += 1;
                if (onUsb && Path.GetDirectoryName(path).TrimEnd('\\').Length <= 2) score += 1;

                int threshold = onUsb ? 4 : 5;
                return score >= threshold ? L.T("heur_prefix") + string.Join(" + ", why) : null;
            }
            catch { return null; }
        }

        static bool ContainsBytes(string path, byte[] p)
        {
            try
            {
                var data = File.ReadAllBytes(path);
                int last = data.Length - p.Length;
                for (int i = 0; i <= last; i++)
                {
                    if (data[i] != p[0]) continue;
                    int j = 1;
                    while (j < p.Length && data[i + j] == p[j]) j++;
                    if (j == p.Length) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>ايقونة الملف التنفيذي شكلها مجلد اصفر (حيلة فايروسات الفلاشة)</summary>
        public static bool LooksLikeFolderIcon(string path)
        {
            try
            {
                using var ico = Icon.ExtractAssociatedIcon(path);
                if (ico == null) return false;
                using var raw = ico.ToBitmap();
                using var bmp = new Bitmap(raw, 32, 32);
                int opaque = 0, yellow = 0;
                for (int y = 0; y < 32; y++)
                    for (int x = 0; x < 32; x++)
                    {
                        var c = bmp.GetPixel(x, y);
                        if (c.A < 128) continue;
                        opaque++;
                        float h = c.GetHue(), s = c.GetSaturation(), v = Math.Max(c.R, Math.Max(c.G, c.B)) / 255f;
                        if (h >= 28 && h <= 58 && s >= 0.35f && v >= 0.45f) yellow++;
                    }
                return opaque > 300 && yellow > opaque * 0.5;
            }
            catch { return false; }
        }
    }

    // =====================================================================
    //  الاستثناءات: ملفات ومجلدات يثق بيها المستخدم
    // =====================================================================
    public static class Exclusions
    {
        const string KeyPath = @"Software\SatLink\USBGuard";

        public static List<string> List()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(KeyPath);
                return (k?.GetValue("Exclusions") as string[])?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
            }
            catch { return new List<string>(); }
        }

        static void Save(List<string> l)
        {
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(KeyPath);
                k.SetValue("Exclusions", l.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), RegistryValueKind.MultiString);
            }
            catch { }
        }

        public static void Add(string path)
        {
            var l = List();
            l.Add(path.TrimEnd('\\'));
            Save(l);
            Settings.Log("استثناء: " + path);
        }

        public static void Remove(string path)
        {
            var l = List();
            l.RemoveAll(x => x.Equals(path, StringComparison.OrdinalIgnoreCase));
            Save(l);
        }

        public static bool IsExcluded(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var p = path.TrimEnd('\\');
            foreach (var e in List())
            {
                if (p.Equals(e, StringComparison.OrdinalIgnoreCase)) return true;
                if (p.StartsWith(e + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    // =====================================================================
    //  مدير العمليات
    // =====================================================================
    public class ProcInfo
    {
        public int Pid;
        public string Name, Path;
        public string Risk; // سبب الشك او null
    }

    public static class ProcessManager
    {
        public static List<ProcInfo> List()
        {
            var list = new List<ProcInfo>();
            int me = System.Diagnostics.Process.GetCurrentProcess().Id;
            try
            {
                using var s = new System.Management.ManagementObjectSearcher("SELECT ProcessId, Name, ExecutablePath FROM Win32_Process");
                foreach (System.Management.ManagementObject mo in s.Get())
                    using (mo)
                    {
                        int pid = Convert.ToInt32(mo["ProcessId"]);
                        if (pid <= 4 || pid == me) continue;
                        var path = mo["ExecutablePath"] as string;
                        var p = new ProcInfo { Pid = pid, Name = mo["Name"] as string ?? "?", Path = path ?? "" };
                        if (!string.IsNullOrEmpty(path)) p.Risk = Assess(path);
                        list.Add(p);
                    }
            }
            catch { }
            return list.OrderByDescending(p => p.Risk != null).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        static string Assess(string path)
        {
            try
            {
                if (Exclusions.IsExcluded(path)) return null;
                var db = SignatureDb.Check(path);
                if (db != null) return db;
                var root = System.IO.Path.GetPathRoot(path);
                bool usb = new DriveInfo(root).DriveType == DriveType.Removable;
                var a = File.GetAttributes(path);
                bool hidden = (a & FileAttributes.Hidden) != 0;
                if (usb) return L.T("proc_usb");
                if (hidden) return L.T("heur_hidden");
                var h = Heuristics.Evaluate(path, false);
                if (h != null) return h;
                var temp = System.IO.Path.GetTempPath();
                if (path.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) return L.T("proc_temp");
            }
            catch { }
            return null;
        }

        public static bool Kill(int pid)
        {
            try { using var p = System.Diagnostics.Process.GetProcessById(pid); p.Kill(); p.WaitForExit(3000); return true; }
            catch { return false; }
        }
    }
}
