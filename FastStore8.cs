using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FastStore8
{
    // ==================== 配置 ====================
    public class IgnoreEntry
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public bool Permanent { get; set; }
    }

    public class CustomEntry
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public string Url { get; set; }
        public string Sha256 { get; set; }
    }

    public class HistoryEntry
    {
        public string Path { get; set; }
        public string Name { get; set; }
        public long Time { get; set; }
    }

    public class Config
    {
        public string DownloadDir { get; set; }
        public int Threads { get; set; }
        public bool AutoOpen { get; set; }
        public int CleanDays { get; set; }
        public List<IgnoreEntry> Ignores { get; set; }
        public List<CustomEntry> Customs { get; set; }
        public List<HistoryEntry> History { get; set; }

        public Config()
        {
            Threads = 8;
            AutoOpen = true;
            CleanDays = 7;
            Ignores = new List<IgnoreEntry>();
            Customs = new List<CustomEntry>();
            History = new List<HistoryEntry>();
            DownloadDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "软件管家");
        }

        /// <summary>程序自己所在的目录：配置就放在这里，随 exe 一起拷走。</summary>
        public static string DirPath
        {
            get
            {
                try
                {
                    var dir = Path.GetDirectoryName(Application.ExecutablePath);
                    if (!string.IsNullOrEmpty(dir)) return dir;
                }
                catch
                {
                    // 取不到 exe 路径时退回当前目录
                }
                return Environment.CurrentDirectory;
            }
        }

        public static string FilePath
        {
            get { return Path.Combine(DirPath, "八线软件管家.json"); }
        }

        /// <summary>配置文件写不进去（例如 exe 放在只有读权限的目录）时为 true，此时设置只在内存生效。</summary>
        public static bool ReadOnly { get; private set; }

        public static Config Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    return Sanitize(new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(FilePath, Encoding.UTF8)));
                }

                // 老版本把配置写在 AppData 里，迁到 exe 同目录后把那边的痕迹清掉
                string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastStore8");
                string legacyFile = Path.Combine(legacy, "config.json");
                if (File.Exists(legacyFile))
                {
                    var cfg = Sanitize(new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(legacyFile, Encoding.UTF8)));
                    if (cfg != null)
                    {
                        cfg.Save();
                        try { Directory.Delete(legacy, true); }
                        catch (Exception ex) { Log.Write("清理旧配置目录失败：" + ex.Message); }
                        return cfg;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("配置读取失败：" + ex.Message);
            }
            return new Config();
        }

        /// <summary>补齐缺失字段并把越界值夹回合法范围。</summary>
        /// <param name="cfg">读出来的配置，可能为 null。</param>
        /// <returns>可安全使用的配置。</returns>
        private static Config Sanitize(Config cfg)
        {
            if (cfg == null) return new Config();
            if (cfg.Ignores == null) cfg.Ignores = new List<IgnoreEntry>();
            // 同一个软件从两个来源（联想库 / winget）忽略过会留下两条记录，这里按软件名合并成一条
            var merged = new List<IgnoreEntry>();
            var map = new Dictionary<string, IgnoreEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var ig in cfg.Ignores)
            {
                string key = Utils.Key(ig.Name);
                if (key.Length == 0) key = "id:" + (ig.Id ?? "");
                var hit = map.ContainsKey(key) ? map[key] : null;
                if (hit == null)
                {
                    map[key] = ig;
                    merged.Add(ig);
                    continue;
                }
                if (ig.Permanent)
                {
                    hit.Permanent = true;
                    hit.Version = "";
                }
            }
            cfg.Ignores = merged;
            if (cfg.Customs == null) cfg.Customs = new List<CustomEntry>();
            if (cfg.History == null) cfg.History = new List<HistoryEntry>();
            if (string.IsNullOrEmpty(cfg.DownloadDir)) cfg.DownloadDir = new Config().DownloadDir;
            if (cfg.Threads < 4 || cfg.Threads > 32) cfg.Threads = 8;
            if (cfg.CleanDays < 1) cfg.CleanDays = 7;
            return cfg;
        }

        public void Save()
        {
            try
            {
                File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(this), Encoding.UTF8);
                ReadOnly = false;
            }
            catch (Exception ex)
            {
                ReadOnly = true;
                Log.Write("配置写入失败（设置只在本次运行有效）：" + ex.Message);
            }
        }
    }

    /// <summary>运行日志只保留在内存里，不落盘；进程结束即消失。</summary>
    public static class Log
    {
        private static readonly List<string> _recent = new List<string>(512);

        public static void Write(string msg)
        {
            try
            {
                lock (_recent)
                {
                    _recent.Add(DateTime.Now.ToString("MM-dd HH:mm:ss") + "  " + msg);
                    if (_recent.Count > 500) _recent.RemoveRange(0, _recent.Count - 500);
                }
            }
            catch
            {
                // 记日志失败不影响主流程
            }
        }

        /// <summary>取最近若干条日志，供界面上的日志查看使用。</summary>
        /// <param name="count">最多返回的条数。</param>
        /// <returns>按时间升序排好的文本。</returns>
        public static string Tail(int count)
        {
            lock (_recent)
            {
                int start = Math.Max(0, _recent.Count - count);
                var sb = new StringBuilder();
                for (int i = start; i < _recent.Count; i++) sb.AppendLine(_recent[i]);
                return sb.ToString();
            }
        }
    }

    // ==================== 工具 ====================
    public static class Utils
    {
        public static string Norm(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder();
            foreach (char c in s.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>去掉名称里的括号备注与结尾版本号，便于和目录里的名字对齐。</summary>
        /// <param name="s">原始名称。</param>
        /// <returns>清理后的名称。</returns>
        public static string CleanName(string s)
        {
            if (s == null) return "";
            string t = Regex.Replace(s, @"[\(（\[【][^\)）\]】]*[\)）\]】]", " ");
            t = Regex.Replace(t, @"\s+v?\d+(\.\d+)*(\s|$)", " ");
            t = Regex.Replace(t, @"\s+-?\s*\d+(\.\d+)+(\s|$)", " ");
            return t.Trim();
        }

        private static string[] SplitVer(string v)
        {
            return Regex.Split(v.Trim(), "[^0-9A-Za-z]+").Where(x => x.Length > 0).ToArray();
        }

        /// <summary>比较版本号，返回 1/0/-1；任一方为空或无法解析时返回 -2（未知）。</summary>
        public static int CompareVer(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return -2;
            var pa = SplitVer(a);
            var pb = SplitVer(b);
            if (pa.Length == 0 || pb.Length == 0) return -2;
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                string x = i < pa.Length ? pa[i] : "0";
                string y = i < pb.Length ? pb[i] : "0";
                long xi, yi;
                bool okx = long.TryParse(x, out xi);
                bool oky = long.TryParse(y, out yi);
                if (okx && oky)
                {
                    if (xi != yi) return xi > yi ? 1 : -1;
                }
                else
                {
                    int c = string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
                    if (c != 0) return c > 0 ? 1 : -1;
                }
            }
            return 0;
        }

        /// <summary>同一个软件的归一键：去掉括号备注、版本号和符号后的小写名字。</summary>
        public static string Key(string s)
        {
            return Norm(CleanName(s ?? ""));
        }

        /// <summary>校验文件的 SHA256，无法读取时按不匹配处理。</summary>
        /// <param name="path">文件路径。</param>
        /// <param name="expected">期望的十六进制哈希。</param>
        /// <returns>一致返回 true。</returns>
        public static bool HashMatches(string path, string expected)
        {
            try
            {
                using (var sha = SHA256.Create())
                using (var fs = File.OpenRead(path))
                {
                    var hash = sha.ComputeHash(fs);
                    var sb = new StringBuilder();
                    foreach (byte b in hash) sb.Append(b.ToString("x2"));
                    return sb.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        public static string SizeText(long bytes)
        {
            if (bytes < 0) return "未知";
            if (bytes >= 1073741824L) return (bytes / 1073741824.0).ToString("N2") + " GB";
            if (bytes >= 1048576L) return (bytes / 1048576.0).ToString("N1") + " MB";
            if (bytes >= 1024L) return (bytes / 1024.0).ToString("N0") + " KB";
            return bytes + " B";
        }
    }

    // ==================== winget 目录 ====================
    public class SoftInfo
    {
        public string Name { get; set; }
        public string Id { get; set; }
        public string Version { get; set; }
        public string Url { get; set; }
        public string Sha256 { get; set; }
        public string DisplayName { get; set; }
        public string Source { get; set; }
    }

    /// <summary>winget 已装清单的一行：显示名、包标识、已装版本与可更新到的版本。</summary>
    public class WingetLocal
    {
        public string Name;
        public string Id;
        public string Version;
        public string Available;
    }

    // ==================== winget 命令行 ====================
    public static class Winget
    {
        private static int _available = -1;

        public static bool Available
        {
            get
            {
                if (_available < 0)
                {
                    try
                    {
                        var raw = Run("winget --version");
                        _available = raw.IndexOf("v", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                     Regex.IsMatch(raw, @"\d+\.\d+") ? 1 : 0;
                    }
                    catch
                    {
                        _available = 0;
                    }
                }
                return _available == 1;
            }
        }

        public static string Run(string cmdline)
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c chcp 65001>nul & " + cmdline + " 2>&1");
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            using (var p = Process.Start(psi))
            {
                var outp = p.StandardOutput.ReadToEnd();
                p.StandardError.ReadToEnd();
                if (!p.WaitForExit(90000))
                {
                    try { p.Kill(); } catch { }
                }
                CleanLogs();
                return outp ?? "";
            }
        }

        private static DateTime _lastLogClean = DateTime.MinValue;

        /// <summary>winget 每次调用都会往本地写日志文件，这里把它清掉（每 30 秒最多清一次，省得反复扫目录）。</summary>
        private static void CleanLogs()
        {
            if ((DateTime.Now - _lastLogClean).TotalSeconds < 30) return;
            _lastLogClean = DateTime.Now;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Logs");
                if (!Directory.Exists(dir)) return;
                foreach (var file in Directory.GetFiles(dir, "*.log", SearchOption.AllDirectories))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch (Exception ex)
            {
                Log.Write("清理 winget 日志失败：" + ex.Message);
            }
        }

        public static List<SoftInfo> Search(string keyword)
        {
            var result = new List<SoftInfo>();
            if (!Available) return result;
            string raw = Run("winget search \"" + keyword.Replace("\"", "") + "\" --source winget --accept-source-agreements --disable-interactivity");
            const string rowPattern = @"^(?<name>.+?)\s+(?<id>[^\s]*?\.[^\s]+?)\s+(?<ver>\S+)\s*(?<rest>.*)$";
            var rx = new Regex(rowPattern);
            foreach (var rawLine in raw.Split('\n'))
            {
                string line = Regex.Replace(rawLine, @"\x1b\[[0-9;]*[a-zA-Z]", "").TrimEnd('\r', ' ');
                if (line.Trim().Length == 0) continue;
                if (Regex.IsMatch(line, @"^\s*-{5,}")) continue;
                if (line.Contains("Name") && line.Contains("Id") && line.Contains("Version")) continue;
                if (!Regex.IsMatch(line, @"[\u4e00-\u9fa5A-Za-z]")) continue;

                var m = rx.Match(line.Trim());
                if (!m.Success) continue;
                string name = m.Groups["name"].Value.Trim();
                string id = m.Groups["id"].Value.Trim();
                string ver = m.Groups["ver"].Value.Trim();
                if (id.IndexOf('.') < 0) continue;
                if (Regex.IsMatch(id, @"[\u4e00-\u9fa5]")) continue;
                if (name.Length == 0) continue;

                result.Add(new SoftInfo { Name = name, Id = id, Version = ver, Source = "winget" });
            }
            return result;
        }

        /// <summary>取某个包的直链、哈希、版本与本地化显示名。</summary>
        public static SoftInfo Show(string id)
        {
            if (!Available) return null;
            string raw = Run("winget show --id \"" + id + "\" --exact --source winget --accept-source-agreements --disable-interactivity");
            if (string.IsNullOrWhiteSpace(raw)) return null;
            raw = Regex.Replace(raw, @"\x1b\[[0-9;]*[a-zA-Z]", "");

            var info = new SoftInfo { Id = id, Source = "winget" };
            var versionMatch = Regex.Match(raw, @"(?m)^Version:\s*(.+)$");
            if (versionMatch.Success) info.Version = versionMatch.Groups[1].Value.Trim();

            var foundMatch = Regex.Match(raw, @"(?m)^Found\s+(.+?)\s+\[(.+?)\]");
            if (foundMatch.Success) info.DisplayName = foundMatch.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(info.DisplayName)) info.DisplayName = info.Name;

            var blocks = Regex.Split(raw, @"(?m)^Installer:\s*$");
            var cands = new List<SoftInfo>();
            foreach (var block in blocks)
            {
                if (!block.Contains("Installer Url:")) continue;
                string url = "", sha = "", arch = "";
                var um = Regex.Match(block, @"(?m)Installer Url:\s*(\S+)");
                if (um.Success) url = um.Groups[1].Value.Trim();
                var sm = Regex.Match(block, @"(?m)Installer SHA256:\s*([A-Fa-f0-9]+)");
                if (sm.Success) sha = sm.Groups[1].Value.Trim().ToLowerInvariant();
                var am = Regex.Match(block, @"(?m)Architecture:\s*(\S+)");
                if (am.Success) arch = am.Groups[1].Value.Trim();
                if (url.Length > 0) cands.Add(new SoftInfo { Url = url, Sha256 = sha, DisplayName = arch });
            }
            if (cands.Count == 0) return null;

            var pick = cands.FirstOrDefault(c => string.Equals(c.DisplayName, "x64", StringComparison.OrdinalIgnoreCase));
            if (pick == null) pick = cands.FirstOrDefault(c => string.IsNullOrEmpty(c.DisplayName));
            if (pick == null) pick = cands[0];

            info.Url = pick.Url;
            info.Sha256 = pick.Sha256;
            return info;
        }

        /// <summary>
        /// 读取 winget 的已装清单，得到 包标识 → 已装版本 的对应关系。
        /// 用于把中文名的本机软件和英文包标识对上（如 微信 ↔ Tencent.WeChat.Universal）。
        /// </summary>
        /// <returns>已装条目列表；winget 不可用时为空列表。</returns>
        public static List<WingetLocal> LocalList()
        {
            var list = new List<WingetLocal>();
            if (!Available) return list;

            list = ParseLocalList(Run("winget list --accept-source-agreements --disable-interactivity"));
            if (list.Count > 0) return list;

            // 偶尔会撞上 winget 自己的源锁，输出为空，再试一次不带 --disable-interactivity 的调用
            return ParseLocalList(Run("winget list --accept-source-agreements"));
        }

        /// <summary>把 winget list 的表格输出解析成条目。</summary>
        /// <param name="raw">命令行原始输出。</param>
        /// <returns>解析出的条目。</returns>
        private static List<WingetLocal> ParseLocalList(string raw)
        {
            var list = new List<WingetLocal>();
            if (string.IsNullOrEmpty(raw)) return list;
            raw = Regex.Replace(raw, @"\x1b\[[0-9;]*[a-zA-Z]", "");
            foreach (var rawLine in raw.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r', ' ');
                if (line.Trim().Length == 0) continue;
                if (Regex.IsMatch(line.Trim(), @"^-{5,}")) continue;
                if (line.Contains("Name") && line.Contains("Id") && line.Contains("Version")) continue;

                var parts = Regex.Split(line.Trim(), @"\s{2,}");
                if (parts.Length < 2) continue;
                string name = parts[0].Trim();
                string id = parts[1].Trim();
                string ver = parts.Length > 2 ? parts[2].Trim() : "";
                string avail = "";
                if (parts.Length > 3)
                {
                    string third = parts[3].Trim();
                    if (third != "winget" && third != "msstore") avail = third;
                }

                // ARP 条目偶尔带 Unknown/(1033) 这类垃圾版本，直接丢掉，免得算出假更新
                if (ver == "Unknown" || (ver.Length > 0 && !Regex.IsMatch(ver, @"^\d"))) ver = "";
                if (avail == "Unknown" || (avail.Length > 0 && !Regex.IsMatch(avail, @"^\d"))) avail = "";
                if (name.Length == 0 || id.Length == 0) continue;
                list.Add(new WingetLocal { Name = name, Id = id, Version = ver, Available = avail });
            }
            return list;
        }

        /// <summary>按显示名在目库里找最像的一个包，用于 winget 认不出的 ARP 条目。</summary>
        /// <param name="name">本机软件的显示名。</param>
        /// <returns>目录里的包；找不到时返回 null。</returns>
        public static SoftInfo FindCatalog(string name)
        {
            if (!Available || string.IsNullOrWhiteSpace(name)) return null;
            string key = Utils.Norm(Utils.CleanName(name));
            if (key.Length < 2) return null;
            var found = Search(Utils.CleanName(name));
            var exact = found.FirstOrDefault(f => Utils.Norm(Utils.CleanName(f.Name)) == key);
            if (exact != null) return exact;

            SoftInfo best = null;
            int bestDiff = 999;
            foreach (var f in found)
            {
                string fk = Utils.Norm(Utils.CleanName(f.Name));
                if (fk.Length < 2) continue;
                if (!fk.Contains(key) && !key.Contains(fk)) continue;
                int diff = Math.Abs(fk.Length - key.Length);
                if (diff > 6) continue;
                if (diff < bestDiff) { bestDiff = diff; best = f; }
            }
            return best;
        }
    }

    // ==================== 联想 / 火绒 软件库 ====================
    /// <summary>联想应用商店（火绒应用商店同源的软件库）的搜索、版本与直链接口。</summary>
    public static class LenovoStore
    {
        private const string Host = "https://lestore.lenovo.com";
        private const string AesKey = "65023EC4BA7420BB";
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        /// <summary>把接口参数按商店要求的 AES-CBC 加密，包成 {"data":"..."} 的报文。</summary>
        /// <param name="json">明文 JSON 参数。</param>
        /// <returns>可直接作为请求体的报文。</returns>
        public static string Envelope(string json)
        {
            var key = Encoding.UTF8.GetBytes(AesKey);
            using (var aes = Aes.Create())
            {
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = key;
                aes.IV = key;
                using (var enc = aes.CreateEncryptor())
                {
                    var bytes = Encoding.UTF8.GetBytes(json);
                    var cipher = enc.TransformFinalBlock(bytes, 0, bytes.Length);
                    return "{\"data\":\"" + Convert.ToBase64String(cipher) + "\"}";
                }
            }
        }

        /// <summary>调用商店接口，返回原始响应正文。</summary>
        /// <param name="path">接口路径。</param>
        /// <param name="json">明文参数 JSON。</param>
        /// <returns>响应正文。</returns>
        public static string Post(string path, string json)
        {
            // 商店接口只认 TLS 1.2 及以上，默认协议栈会握手失败
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create(Host + path);
            req.Method = "POST";
            req.ContentType = "application/json";
            req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
            req.Headers["Origin"] = Host;
            req.Referer = Host + "/";
            req.Timeout = 20000;
            req.ReadWriteTimeout = 20000;
            var body = Encoding.UTF8.GetBytes(Envelope(json));
            req.ContentLength = body.Length;
            using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
            using (var resp = req.GetResponse())
            using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return reader.ReadToEnd();
        }

        /// <summary>按名字搜索软件库。</summary>
        /// <param name="keyword">要搜的名字。</param>
        /// <returns>命中的软件；接口异常时为空列表。</returns>
        public static List<SoftInfo> Search(string keyword)
        {
            var list = new List<SoftInfo>();
            if (string.IsNullOrWhiteSpace(keyword)) return list;
            try
            {
                var raw = Post("/api/webstorecontents/search/contents", Json.Serialize(new Dictionary<string, object> { { "searchKey", keyword.Trim() } }));
                var root = Obj(Json.DeserializeObject(raw));
                var data = Obj(Get(root, "data"));
                foreach (var item in Arr(Get(data, "apps")))
                {
                    var app = Obj(item);
                    string id = Str(Get(app, "softID"));
                    string name = Str(Get(app, "softName"));
                    if (id.Length == 0 || name.Length == 0) continue;
                    string version = "";
                    var biz = Obj(Get(app, "bizInfo"));
                    if (biz == null) biz = Obj(JsonSafe(Str(Get(app, "bizInfo"))));
                    if (biz != null) version = Str(Get(biz, "version"));
                    list.Add(new SoftInfo
                    {
                        Name = name,
                        DisplayName = name,
                        Id = "lenovo:" + id,
                        Version = version,
                        Source = "联想库"
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Write("软件库搜索失败 " + keyword + "：" + ex.Message);
            }
            return list;
        }

        /// <summary>按软件库编号取详情（版本、大小）。</summary>
        /// <param name="softId">不带 lenovo: 前缀的编号。</param>
        /// <returns>详情；取不到时返回 null。</returns>
        public static SoftInfo Detail(string softId)
        {
            if (string.IsNullOrEmpty(softId)) return null;
            try
            {
                var raw = Post("/api/webstorecontents/app/details", Json.Serialize(new Dictionary<string, object> { { "softId", softId } }));
                var root = Obj(Json.DeserializeObject(raw));
                var data = Obj(Get(root, "data"));
                if (data == null) return null;
                return new SoftInfo
                {
                    Name = Str(Get(data, "softName")),
                    DisplayName = Str(Get(data, "softName")),
                    Id = "lenovo:" + softId,
                    Version = Str(Get(data, "version")),
                    Source = "联想库"
                };
            }
            catch (Exception ex)
            {
                Log.Write("取软件库详情失败 " + softId + "：" + ex.Message);
                return null;
            }
        }

        /// <summary>取某个软件的下载直链（签名地址有时效，下载前现取）。</summary>
        /// <param name="softId">不带 lenovo: 前缀的编号。</param>
        /// <returns>直链；取不到时为空字符串。</returns>
        public static string DownloadUrl(string softId)
        {
            if (string.IsNullOrEmpty(softId)) return "";
            try
            {
                var raw = Post("/api/webstorecontents/download/getDownloadUrl",
                    Json.Serialize(new Dictionary<string, object>
                    {
                        { "product", "3" },
                        { "softId", softId },
                        { "type", "0" },
                        { "bizType", "1" }
                    }));
                var root = Obj(Json.DeserializeObject(raw));
                var data = Obj(Get(root, "data"));
                foreach (var item in Arr(Get(data, "downloadUrls")))
                {
                    string url = Str(Get(Obj(item), "downLoadUrl"));
                    if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return url;
                }
                foreach (var item in Arr(Get(data, "downloadUrls")))
                {
                    string url = Str(Get(Obj(item), "downLoadUrl"));
                    if (url.Length > 0) return url;
                }
            }
            catch (Exception ex)
            {
                Log.Write("取软件库直链失败 " + softId + "：" + ex.Message);
            }
            return "";
        }

        private static Dictionary<string, object> Obj(object o)
        {
            return o as Dictionary<string, object>;
        }

        private static List<object> Arr(object o)
        {
            var list = new List<object>();
            if (o is System.Collections.IList il)
            {
                foreach (var i in il) list.Add(i);
                return list;
            }
            if (o is Dictionary<string, object> || o is string || o == null) return list;
            if (o is System.Collections.IEnumerable en)
            {
                foreach (var i in en) list.Add(i);
            }
            return list;
        }

        private static object Get(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v = null;
            return d.TryGetValue(key, out v) ? v : null;
        }

        private static string Str(object o)
        {
            return o == null ? "" : Convert.ToString(o);
        }

        private static object JsonSafe(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { return Json.DeserializeObject(s); }
            catch { return null; }
        }
    }

    // ==================== 本地已装软件 ====================
    public class LocalApp
    {
        public string Name { get; set; }
        public string Version { get; set; }
        public string Publisher { get; set; }
        public string Location { get; set; }
        public string Uninstall { get; set; }
    }

    public static class Inventory
    {
        public static List<LocalApp> Scan()
        {
            var list = new List<LocalApp>();
            Add(RegistryHive.LocalMachine, RegistryView.Registry64, list);
            Add(RegistryHive.LocalMachine, RegistryView.Registry32, list);
            Add(RegistryHive.CurrentUser, RegistryView.Default, list);

            var dedup = new List<LocalApp>();
            var seen = new Dictionary<string, LocalApp>();
            foreach (var app in list)
            {
                string key = Utils.Norm(app.Name);
                if (key.Length == 0) continue;
                if (seen.ContainsKey(key))
                {
                    var old = seen[key];
                    if (Utils.CompareVer(app.Version, old.Version) > 0) seen[key] = app;
                    continue;
                }
                seen[key] = app;
            }
            dedup = seen.Values.ToList();
            return dedup.OrderBy(x => x.Name, StringComparer.CurrentCulture).ToList();
        }

        private static void Add(RegistryHive hive, RegistryView view, List<LocalApp> list)
        {
            try
            {
                using (var baseKey = RegistryKey.OpenBaseKey(hive, view))
                using (var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                {
                    if (uninstall == null) return;
                    foreach (var name in uninstall.GetSubKeyNames())
                    {
                        try
                        {
                            using (var key = uninstall.OpenSubKey(name))
                            {
                                if (key == null) continue;
                                string display = key.GetValue("DisplayName") as string;
                                if (string.IsNullOrWhiteSpace(display)) continue;
                                object sysComp = key.GetValue("SystemComponent");
                                if (sysComp is int && (int)sysComp == 1) continue;
                                if (key.GetValue("ParentKeyName") != null) continue;
                                string releaseType = key.GetValue("ReleaseType") as string;
                                if (releaseType != null && (releaseType.Equals("Update", StringComparison.OrdinalIgnoreCase)
                                                            || releaseType.Equals("Hotfix", StringComparison.OrdinalIgnoreCase)
                                                            || releaseType.Equals("Security Update", StringComparison.OrdinalIgnoreCase)))
                                    continue;

                                list.Add(new LocalApp
                                {
                                    Name = display.Trim(),
                                    Version = (key.GetValue("DisplayVersion") as string ?? "").Trim(),
                                    Publisher = (key.GetValue("Publisher") as string ?? "").Trim(),
                                    Location = (key.GetValue("InstallLocation") as string ?? "").Trim(),
                                    Uninstall = (key.GetValue("UninstallString") as string ?? "").Trim()
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Write("读取已装软件失败 " + name + "：" + ex.Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("枚举注册表失败：" + ex.Message);
            }
        }
    }

    // ==================== 多线程下载 ====================
    /// <summary>把文件切成小分片、由多条连接抢着领：某条连接被限速只影响一个分片，不会把整体速度拖死。</summary>
    public class Downloader
    {
        public long TotalSize = -1;
        public long Done;
        public string Status = "准备中";
        public string Error;
        public bool Finished;
        public bool Cancelled;
        public bool RangeOk;
        public string OutPath;
        public int Threads = 8;

        private HttpClient _client;
        private string _url;
        private string _tmpDir;
        private long _chunkSize = 4L * 1048576L;
        private int _chunkCount;
        private readonly Queue<int> _todo = new Queue<int>();
        private readonly object _todoLock = new object();
        private int[] _attempts;
        private volatile bool _paused;
        private volatile int _inflight;
        private long _lastProgress = Environment.TickCount;

        public Downloader()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            // .NET Framework 默认同一主机只允许 2 条连接，多线程会被排队成 2 路，这里放开
            ServicePointManager.DefaultConnectionLimit = 128;
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.None,
                UseCookies = false,
                MaxConnectionsPerServer = 128
            };
            _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(180) };
            _client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
            _client.DefaultRequestHeaders.Add("Accept", "*/*");
        }

        /// <summary>是否处于暂停状态。</summary>
        public bool Paused { get { return _paused; } }

        /// <summary>暂停：断开现有连接立刻停流，已下好的分片留在磁盘上等继续。</summary>
        public void Pause()
        {
            if (Finished || !string.IsNullOrEmpty(Error) || Cancelled) return;
            _paused = true;
            Status = "已暂停";
            // 分段下载靠断连接立刻停流；单线下载只让读循环等在这里，免得把连接判成失败
            if (RangeOk) KickConnections();
        }

        /// <summary>继续：重新建立连接，从每个分片已有长度接着下。</summary>
        public void Resume()
        {
            if (Finished || Cancelled) return;
            if (!_paused) return;
            _paused = false;
            Status = "下载中（" + Threads + " 线 / " + _chunkCount + " 分片）";
            _lastProgress = Environment.TickCount;
        }

        /// <summary>取消：停掉所有连接，并清掉本任务的分片目录。</summary>
        public void Cancel()
        {
            if (Finished) return;
            Cancelled = true;
            _paused = false;
            Status = "已取消";
            KickConnections();
        }

        public void Start(string url, string outPath, int threads)
        {
            Threads = Math.Max(1, Math.Min(32, threads));
            OutPath = outPath;
            _url = url;
            Task.Run(() => Run());
        }

        private void KickConnections()
        {
            try { _client.CancelPendingRequests(); }
            catch (Exception ex) { Log.Write("断开连接失败：" + ex.Message); }
        }

        private void Run()
        {
            _tmpDir = OutPath + ".8dl";
            try
            {
                Status = "探测文件信息";
                Probe(_url);
                if (TotalSize <= 0) throw new Exception("服务器没有返回文件大小，无法多线程下载");
                if (Cancelled) { Status = "已取消"; Cleanup(); return; }

                if (!RangeOk || TotalSize < 8L * 1048576L || Threads <= 1)
                {
                    if (Directory.Exists(_tmpDir)) Directory.Delete(_tmpDir, true);
                    SingleDownload();
                }
                else
                {
                    Parallel();
                }
                if (Cancelled) { Status = "已取消"; Cleanup(); return; }
                Finished = true;
                Status = "下载完成";
                Log.Write("下载完成 " + OutPath);
            }
            catch (Exception ex)
            {
                if (Cancelled) { Status = "已取消"; Cleanup(); return; }
                Error = ex.Message;
                Status = "出错：" + ex.Message;
                Log.Write("下载失败 " + _url + " : " + ex.Message);
                Cleanup();
            }
        }

        /// <summary>取消或失败时清掉分片目录，不留垃圾。</summary>
        private void Cleanup()
        {
            try { if (Directory.Exists(_tmpDir)) Directory.Delete(_tmpDir, true); }
            catch (Exception ex) { Log.Write("清理分片目录失败：" + ex.Message); }
        }

        private void Probe(string url)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using (var resp = _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                var range = resp.Content.Headers.ContentRange;
                if (resp.StatusCode == HttpStatusCode.PartialContent && range != null && range.Length.HasValue)
                {
                    RangeOk = true;
                    TotalSize = range.Length.Value;
                }
                else
                {
                    RangeOk = false;
                    TotalSize = resp.Content.Headers.ContentLength.HasValue ? resp.Content.Headers.ContentLength.Value : -1;
                }
            }
        }

        private void SingleDownload()
        {
            Status = "单线下载（该地址不支持分段）";
            var req = new HttpRequestMessage(HttpMethod.Get, _url);
            using (var resp = _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                resp.EnsureSuccessStatusCode();
                using (var src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                using (var fs = new FileStream(OutPath, FileMode.Create, FileAccess.Write, FileShare.None, 1048576))
                {
                    var buf = new byte[65536];
                    int r;
                    while (true)
                    {
                        if (Cancelled) return;
                        while (_paused && !Cancelled) Thread.Sleep(100);
                        r = src.Read(buf, 0, buf.Length);
                        if (r <= 0) break;
                        fs.Write(buf, 0, r);
                        Interlocked.Add(ref Done, r);
                    }
                }
            }
        }

        private string PartPath(int idx)
        {
            return Path.Combine(_tmpDir, "p" + idx.ToString("D5"));
        }

        private void Parallel()
        {
            if (Directory.Exists(_tmpDir)) Directory.Delete(_tmpDir, true);
            Directory.CreateDirectory(_tmpDir);

            // 分片要足够小，尾段才不会只剩一两条慢连接在跑
            long target = TotalSize / (Threads * 6L);
            _chunkSize = Math.Max(1048576L, Math.Min(8388608L, target));
            _chunkCount = (int)((TotalSize + _chunkSize - 1) / _chunkSize);
            _attempts = new int[_chunkCount];
            Done = 0;
            lock (_todoLock)
            {
                _todo.Clear();
                for (int i = 0; i < _chunkCount; i++) _todo.Enqueue(i);
            }
            _lastProgress = Environment.TickCount;
            Status = "下载中（" + Threads + " 线 / " + _chunkCount + " 分片）";

            var workers = new List<Task>();
            for (int i = 0; i < Threads; i++) workers.Add(Task.Run(() => Worker()));
            var watcher = Task.Run(() => Watchdog());
            try
            {
                Task.WaitAll(workers.ToArray());
            }
            catch (AggregateException aex)
            {
                var inner = aex.Flatten().InnerExceptions.FirstOrDefault();
                throw new Exception(inner == null ? aex.Message : inner.Message);
            }

            if (Cancelled) { Status = "已取消"; return; }

            Status = "合并分片";
            for (int i = 0; i < _chunkCount; i++)
            {
                long want = Math.Min(_chunkSize, TotalSize - i * _chunkSize);
                string part = PartPath(i);
                if (!File.Exists(part) || new FileInfo(part).Length != want)
                    throw new Exception("分片 " + i + " 始终下不完整，已停止（可点继续重试）");
            }
            using (var outStream = new FileStream(OutPath, FileMode.Create, FileAccess.Write, FileShare.None, 1048576))
            {
                var buf = new byte[1048576];
                for (int i = 0; i < _chunkCount; i++)
                {
                    using (var fs = new FileStream(PartPath(i), FileMode.Open, FileAccess.Read, FileShare.Read, 1048576))
                    {
                        int r;
                        while ((r = fs.Read(buf, 0, buf.Length)) > 0) outStream.Write(buf, 0, r);
                    }
                }
            }
            Cleanup();
        }

        /// <summary>校验连接有没有彻底卡死：整体长时间没有任何字节增长就踢掉全部连接重连。</summary>
        private void Watchdog()
        {
            long lastKick = Environment.TickCount;
            while (!Finished && !Cancelled && !_paused)
            {
                Thread.Sleep(1000);
                if (Finished || Cancelled || _paused) return;
                int idle = Environment.TickCount - (int)Interlocked.Read(ref _lastProgress);
                if (_inflight > 0 && idle > 7000 && Environment.TickCount - lastKick > 12000)
                {
                    lastKick = Environment.TickCount;
                    Log.Write("下载停滞 " + idle + " 毫秒，重连全部分片");
                    KickConnections();
                }
            }
        }

        private int Dequeue()
        {
            lock (_todoLock)
            {
                return _todo.Count > 0 ? _todo.Dequeue() : -1;
            }
        }

        private void Requeue(int idx)
        {
            lock (_todoLock) { _todo.Enqueue(idx); }
        }

        private void Worker()
        {
            while (true)
            {
                if (Cancelled) return;
                if (_paused) { Thread.Sleep(120); continue; }

                int idx = Dequeue();
                if (idx < 0) return;

                Interlocked.Increment(ref _inflight);
                try
                {
                    FetchChunk(idx);
                }
                catch (PauseSignal)
                {
                    Requeue(idx);
                    Thread.Sleep(120);
                }
                catch (OperationCanceledException)
                {
                    if (Cancelled) return;
                    Requeue(idx);
                }
                catch (Exception ex)
                {
                    if (Cancelled) return;
                    if (_paused)
                    {
                        Requeue(idx);
                        Thread.Sleep(120);
                    }
                    else
                    {
                        int tries = Interlocked.Increment(ref _attempts[idx]);
                        if (tries <= 6)
                        {
                            Log.Write("分片 " + idx + " 第 " + tries + " 次重试：" + ex.Message);
                            Requeue(idx);
                            Thread.Sleep(400);
                        }
                        else
                        {
                            throw new Exception("分片 " + idx + " 下载失败：" + ex.Message);
                        }
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _inflight);
                }
            }
        }

        private void FetchChunk(int idx)
        {
            long start = idx * _chunkSize;
            long len = Math.Min(_chunkSize, TotalSize - start);
            long end = start + len - 1;
            string part = PartPath(idx);

            long have = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (have > len) { File.Delete(part); Interlocked.Add(ref Done, -have); have = 0; }
            if (have == len) return;

            var req = new HttpRequestMessage(HttpMethod.Get, _url);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start + have, end);
            using (var resp = _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new Exception("服务器拒绝分段请求（HTTP " + (int)resp.StatusCode + "）");
                using (var src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                using (var fs = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.Read, 65536))
                {
                    var buf = new byte[65536];
                    int r;
                    while (true)
                    {
                        if (Cancelled) throw new OperationCanceledException();
                        if (_paused) throw new PauseSignal();
                        r = src.Read(buf, 0, buf.Length);
                        if (r <= 0) break;
                        fs.Write(buf, 0, r);
                        Interlocked.Add(ref Done, r);
                        Interlocked.Exchange(ref _lastProgress, Environment.TickCount);
                    }
                }
            }

            if (new FileInfo(part).Length != len)
                throw new Exception("分片长度不足（" + new FileInfo(part).Length + "/" + len + "）");
        }

        /// <summary>内部用：暂停时中断读流，让分片保留已下部分并退回队列。</summary>
        private class PauseSignal : Exception
        {
        }
    }

    // ==================== 下载任务管理 ====================
    public class DownloadJob
    {
        public string Name;
        public string Url;
        public string OutPath;
        public string Sha;
        public Downloader Dl;
        public bool Started;
        public bool Closed;
        public string SpeedText = "";
        public long LastBytes;
        public int LastTick;
        public string Note = "";
    }

    /// <summary>下载任务队列：加入的任务立刻开跑，同时跑几个不限，每个任务用配置里的线程数。</summary>
    public class DownloadCenter
    {
        private readonly Config _cfg;

        /// <summary>全部任务，按加入顺序排列。</summary>
        public readonly List<DownloadJob> Jobs = new List<DownloadJob>();

        /// <summary>构造一个任务队列。</summary>
        /// <param name="cfg">当前配置，用来取线程数与自动打开开关。</param>
        public DownloadCenter(Config cfg)
        {
            _cfg = cfg;
        }

        /// <summary>最多同时运行的任务数（不限制）。</summary>
        public int MaxParallel { get { return int.MaxValue; } }

        /// <summary>加一个下载任务：同一个输出文件已在排队时不重复加。</summary>
        /// <param name="name">显示名。</param>
        /// <param name="url">直链。</param>
        /// <param name="outPath">安装包保存路径。</param>
        /// <param name="sha">可选校验值。</param>
        /// <returns>新建或被复用的任务。</returns>
        public DownloadJob Add(string name, string url, string outPath, string sha)
        {
            foreach (var j in Jobs)
            {
                if (!j.Closed && string.Equals(j.OutPath, outPath, StringComparison.OrdinalIgnoreCase)) return j;
            }
            var job = new DownloadJob { Name = name, Url = url, OutPath = outPath, Sha = sha };
            Jobs.Add(job);
            Pump();
            return job;
        }

        private void Pump()
        {
            foreach (var job in Jobs)
            {
                if (job.Started || job.Closed) continue;
                job.Started = true;
                job.Dl = new Downloader();
                job.LastBytes = 0;
                job.LastTick = Environment.TickCount;
                job.Dl.Start(job.Url, job.OutPath, _cfg.Threads);
            }
        }

        /// <summary>最近一个已启动的任务，给底部进度条用。</summary>
        /// <returns>任务；还没有任务时返回 null。</returns>
        public Downloader Latest()
        {
            for (int i = Jobs.Count - 1; i >= 0; i--)
            {
                if (Jobs[i].Dl != null) return Jobs[i].Dl;
            }
            return null;
        }

        /// <summary>界面定时器调用：把跑到终点的任务收尾（校验、记历史、自动打开），再补起排队中的任务。</summary>
        public void Tick()
        {
            bool changed = false;
            foreach (var job in Jobs)
            {
                if (job.Dl == null || job.Closed) continue;
                var d = job.Dl;
                if (!(d.Finished || d.Cancelled || !string.IsNullOrEmpty(d.Error))) continue;
                job.Closed = true;
                if (d.Finished) Finish(job);
                changed = true;
            }
            if (changed) Pump();
        }

        private void Finish(DownloadJob job)
        {
            string verdict = "未校验";
            if (!string.IsNullOrEmpty(job.Sha))
                verdict = Utils.HashMatches(job.OutPath, job.Sha) ? "SHA256 校验通过" : "SHA256 不一致";
            job.Note = verdict;

            _cfg.History.RemoveAll(h => h.Path == job.OutPath);
            _cfg.History.Add(new HistoryEntry { Path = job.OutPath, Name = job.Name, Time = DateTime.UtcNow.Ticks });
            _cfg.Save();
            Log.Write("下载完成 " + job.OutPath + "（" + verdict + "）");

            if (_cfg.AutoOpen && verdict != "SHA256 不一致")
            {
                try { Process.Start(job.OutPath); }
                catch (Exception ex) { Log.Write("自动打开安装包失败：" + ex.Message); }
            }
        }

        /// <summary>暂停或继续一个任务。</summary>
        /// <param name="job">目标任务。</param>
        public void PauseToggle(DownloadJob job)
        {
            if (job == null || job.Dl == null || job.Closed) return;
            if (job.Dl.Paused) job.Dl.Resume(); else job.Dl.Pause();
        }

        /// <summary>取消一个任务：断开连接并清掉它的分片目录。</summary>
        /// <param name="job">目标任务。</param>
        public void Cancel(DownloadJob job)
        {
            if (job == null || job.Closed) return;
            if (job.Dl != null) job.Dl.Cancel();
            job.Closed = true;
            Pump();
        }

        /// <summary>全部在跑的任务一起暂停或继续。</summary>
        public void PauseAll()
        {
            foreach (var job in Jobs)
            {
                if (job.Dl == null || job.Closed) continue;
                if (job.Dl.Paused) job.Dl.Resume(); else job.Dl.Pause();
            }
        }

        /// <summary>把已经结束的任务从列表里去掉。</summary>
        public void ClearClosed()
        {
            Jobs.RemoveAll(j => j.Closed);
        }
    }

    // ==================== 安装包自动清理 ====================
    public static class Cleaner
    {
        /// <summary>只删除本程序下载过、且超过保留天数的安装包，不动用户自己的文件。</summary>
        public static string Sweep(Config cfg)
        {
            int removed = 0;
            long bytes = 0;
            var keep = new List<HistoryEntry>();
            long now = DateTime.UtcNow.Ticks;
            long limit = TimeSpan.FromDays(Math.Max(1, cfg.CleanDays)).Ticks;

            foreach (var h in cfg.History.ToList())
            {
                if (string.IsNullOrEmpty(h.Path)) continue;
                if (!File.Exists(h.Path))
                {
                    continue;
                }
                if (now - h.Time >= limit)
                {
                    try
                    {
                        long size = new FileInfo(h.Path).Length;
                        File.Delete(h.Path);
                        removed++;
                        bytes += size;
                    }
                    catch (Exception ex)
                    {
                        Log.Write("清理失败 " + h.Path + "：" + ex.Message);
                        keep.Add(h);
                    }
                }
                else
                {
                    keep.Add(h);
                }
            }
            cfg.History = keep;
            cfg.Save();
            return "已清理 " + removed + " 个超过 " + cfg.CleanDays + " 天的安装包，释放 " + Utils.SizeText(bytes);
        }
    }

    // ==================== 主界面 ====================
    public class MainForm : Form
    {
        private Config _cfg;
        private List<LocalApp> _local = new List<LocalApp>();
        private Dictionary<string, LocalApp> _localMap = new Dictionary<string, LocalApp>();
        private List<SoftInfo> _libRows = new List<SoftInfo>();
        private Dictionary<string, LocalApp> _localById = new Dictionary<string, LocalApp>(StringComparer.OrdinalIgnoreCase);
        private List<WingetLocal> _wingetLocalCache;
        private Dictionary<string, List<WingetLocal>> _wlByName = new Dictionary<string, List<WingetLocal>>(StringComparer.OrdinalIgnoreCase);
        private List<SoftInfo> _updateRows = new List<SoftInfo>();
        private Dictionary<string, SoftInfo> _lenovoHits = new Dictionary<string, SoftInfo>(StringComparer.OrdinalIgnoreCase);
        private volatile bool _lenovoScanning;
        private DateTime _lastLibRefresh = DateTime.MinValue;
        private int _lenovoHitCount;
        private bool _wingetRetried;
        private bool _searching;
        private volatile bool _deepScanning;
        private System.Windows.Forms.Timer _timer;
        private long _lastBytes;
        private DateTime _lastTick;
        private string _pendingSha;
        private string _pendingPath;

        // 控件
        private TabControl _tabs;
        private ListView _lvDl;
        private Button _btnDlPause, _btnDlCancel, _btnDlOpen, _btnDlPauseAll, _btnDlClear;
        private Label _lblDlHint;
        private DownloadCenter _dc;
        private TextBox _txtSearch;
        private Button _btnSearch;
        private ListView _lvLib;
        private Button _btnDownload, _btnCompare, _btnIgnoreOnce, _btnIgnoreAll, _btnCustomUrl, _btnShowUpdates;
        private ListView _lvLocal;
        private Button _btnRefreshLocal, _btnCheckUpdate;
        private ListView _lvIgnore;
        private Button _btnMakePermanent, _btnUnignore, _btnClearIgnore;
        private NumericUpDown _numThreads;
        private TextBox _txtDir;
        private CheckBox _chkAutoOpen;
        private NumericUpDown _numDays;
        private Label _lblWinget;
        private Label _lblCfg;
        private ProgressBar _pb;
        private Label _lblState;
        private Label _lblSpeed;

        public MainForm()
        {
            _cfg = Config.Load();
            _dc = new DownloadCenter(_cfg);
            BuildUi();
            LoadLocal();
            Shown += (s, e) => { if (_wingetLocalCache != null) ApplyWingetLocal(); };
            FillIgnoreList();
            _lblWinget.Text = Winget.Available
                ? "winget 官方库：可用（国产软件同时可用联想库/火绒同源）"
                : "winget 官方库：暂时取不到（联想库和自定义地址仍然可用）";

            try
            {
                _lblState.Text = Cleaner.Sweep(_cfg);
            }
            catch (Exception ex)
            {
                Log.Write("启动清理失败：" + ex.Message);
            }

            _lblState.Text = "正在自动检测本机软件的更新…";
        }

        private void BuildUi()
        {
            Text = "八线软件管家";
            Width = 1040;
            Height = 740;
            MinimumSize = new Size(900, 640);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = Color.FromArgb(247, 248, 250);

            _tabs = new TabControl { Padding = new Point(14, 6) };
            Controls.Add(_tabs);

            // ---- 下载 ----
            var pageDl = new TabPage("下载") { BackColor = Color.FromArgb(247, 248, 250), Padding = new Padding(10) };
            _tabs.TabPages.Add(pageDl);

            var bottomDl = new Panel { Height = 40 };
            bottomDl.BackColor = Color.FromArgb(247, 248, 250);
            pageDl.Controls.Add(bottomDl);

            _lvDl = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = true,
                HideSelection = false,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvDl.Columns.Add("软件", 210);
            _lvDl.Columns.Add("进度", 250);
            _lvDl.Columns.Add("速度", 100);
            _lvDl.Columns.Add("状态", 300);
            pageDl.Controls.Add(_lvDl);

            _btnDlPause = MakeButton("暂停 / 继续", 0, 4, 118, 30, Color.FromArgb(240, 240, 240), Color.Black);
            _btnDlCancel = MakeButton("取消", 126, 4, 76, 30, Color.FromArgb(240, 240, 240), Color.Black);
            _btnDlOpen = MakeButton("打开文件", 210, 4, 94, 30, Color.FromArgb(240, 240, 240), Color.Black);
            _btnDlPauseAll = MakeButton("全部暂停", 312, 4, 94, 30, Color.FromArgb(240, 240, 240), Color.Black);
            _btnDlClear = MakeButton("清除已完成", 414, 4, 104, 30, Color.FromArgb(240, 240, 240), Color.Black);
            bottomDl.Controls.AddRange(new Control[] { _btnDlPause, _btnDlCancel, _btnDlOpen, _btnDlPauseAll, _btnDlClear });

            _lblDlHint = new Label
            {
                Location = new Point(532, 10),
                AutoSize = true,
                ForeColor = Color.FromArgb(120, 120, 120),
                Text = "任务数量不限，每个任务用「设置」里的线程数"
            };
            bottomDl.Controls.Add(_lblDlHint);

            // 这页不靠 Dock，按实际尺寸自己摆，免得列表把下面按钮吃掉
            Action layoutDl = () =>
            {
                int w = Math.Max(200, pageDl.ClientSize.Width - 20);
                int h = Math.Max(120, pageDl.ClientSize.Height - 20);
                _lvDl.SetBounds(10, 10, w, h - 46);
                bottomDl.SetBounds(10, h - 34, w, 36);
            };
            pageDl.Resize += (s, e) => layoutDl();
            layoutDl();

            _btnDlPause.Click += (s, e) => { var j = SelectedJob(); _dc.PauseToggle(j); RefreshDownloadList(); };
            _btnDlCancel.Click += (s, e) => { var j = SelectedJob(); _dc.Cancel(j); RefreshDownloadList(); };
            _btnDlOpen.Click += (s, e) => OpenJobFile(SelectedJob());
            _btnDlPauseAll.Click += (s, e) => { _dc.PauseAll(); RefreshDownloadList(); };
            _btnDlClear.Click += (s, e) => { _dc.ClearClosed(); RefreshDownloadList(); };

            // ---- 软件库 ----
            var pageLib = new TabPage("软件库") { BackColor = Color.FromArgb(247, 248, 250), Padding = new Padding(10) };
            _tabs.TabPages.Add(pageLib);

            var topLib = new Panel { Dock = DockStyle.Top, Height = 86 };
            pageLib.Controls.Add(topLib);

            _txtSearch = new TextBox { Location = new Point(0, 6), Width = 620, Font = new Font("Microsoft YaHei UI", 10F) };
            topLib.Controls.Add(_txtSearch);

            _btnSearch = MakeButton("搜索", 628, 4, 88, 32, Color.FromArgb(0, 120, 215), Color.White);
            topLib.Controls.Add(_btnSearch);

            var hint = new Label
            {
                Text = "目录来自 winget 官方库 + 联想库（火绒应用商店同源）；也可给任意软件填自定义下载地址。",
                Location = new Point(0, 48),
                AutoSize = true,
                ForeColor = Color.FromArgb(120, 120, 120)
            };
            topLib.Controls.Add(hint);
            topLib.Resize += (s, e) => { _btnSearch.Left = topLib.Width - 96; };

            var bottomLib = new Panel { Dock = DockStyle.Bottom, Height = 50 };
            pageLib.Controls.Add(bottomLib);

            _lvLib = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = false,
                HideSelection = false,
                MultiSelect = true,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvLib.Columns.Add("名称", 240);
            _lvLib.Columns.Add("目录版本", 110);
            _lvLib.Columns.Add("本地版本", 110);
            _lvLib.Columns.Add("状态", 190);
            _lvLib.Columns.Add("来源", 90);
            _lvLib.Columns.Add("包标识", 230);
            pageLib.Controls.Add(_lvLib);
            _lvLib.BringToFront();

            var menuLib = new ContextMenuStrip();
            menuLib.Items.Add("更新这个软件（下载安装）", null, (s, e) => DoDownload());
            menuLib.Items.Add("一键更新选中的全部", null, (s, e) => DoDownload());
            menuLib.Items.Add("对比版本", null, (s, e) => DoCompare());
            menuLib.Items.Add("忽略本次更新", null, (s, e) => DoIgnore(false));
            menuLib.Items.Add("永久忽略", null, (s, e) => DoIgnore(true));
            menuLib.Items.Add("自定义下载地址", null, (s, e) => DoCustomUrl());
            _lvLib.ContextMenuStrip = menuLib;
            _lvLib.MouseUp += (s, e) => SelectRowUnderCursor(_lvLib, e);

            _btnDownload = MakeButton("下载安装", 0, 8, 112, 32, Color.FromArgb(0, 153, 82), Color.White);
            _btnCompare = MakeButton("对比版本", 118, 8, 100, 32, Color.FromArgb(240, 240, 240), Color.Black);
            _btnIgnoreOnce = MakeButton("忽略本次", 224, 8, 96, 32, Color.FromArgb(240, 240, 240), Color.Black);
            _btnIgnoreAll = MakeButton("永久忽略", 326, 8, 96, 32, Color.FromArgb(240, 240, 240), Color.Black);
            _btnCustomUrl = MakeButton("自定义下载地址", 428, 8, 140, 32, Color.FromArgb(240, 240, 240), Color.Black);
            _btnShowUpdates = MakeButton("只看可更新", 576, 8, 110, 32, Color.FromArgb(240, 240, 240), Color.Black);
            bottomLib.Controls.AddRange(new Control[] { _btnDownload, _btnCompare, _btnIgnoreOnce, _btnIgnoreAll, _btnCustomUrl, _btnShowUpdates });

            // ---- 已安装 ----
            var pageLocal = new TabPage("已安装软件") { BackColor = Color.FromArgb(247, 248, 250), Padding = new Padding(10) };
            _tabs.TabPages.Add(pageLocal);

            var topLocal = new Panel { Dock = DockStyle.Top, Height = 44 };
            pageLocal.Controls.Add(topLocal);
            _btnRefreshLocal = MakeButton("刷新本机软件目录", 0, 6, 150, 30, Color.FromArgb(240, 240, 240), Color.Black);
            _btnCheckUpdate = MakeButton("重新检测全部更新", 158, 6, 168, 30, Color.FromArgb(0, 120, 215), Color.White);
            topLocal.Controls.AddRange(new Control[] { _btnRefreshLocal, _btnCheckUpdate });

            _lvLocal = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = true,
                HideSelection = false,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvLocal.Columns.Add("名称", 280);
            _lvLocal.Columns.Add("已装版本", 120);
            _lvLocal.Columns.Add("最新版本", 110);
            _lvLocal.Columns.Add("状态", 150);
            _lvLocal.Columns.Add("发布者", 200);
            _lvLocal.Columns.Add("安装位置", 240);
            pageLocal.Controls.Add(_lvLocal);
            _lvLocal.BringToFront();

            var menuLocal = new ContextMenuStrip();
            menuLocal.Items.Add("更新这个软件", null, (s, e) => DoUpdateLocal());
            menuLocal.Items.Add("在软件库搜索它", null, (s, e) => SearchForLocal());
            _lvLocal.ContextMenuStrip = menuLocal;
            _lvLocal.MouseUp += (s, e) => SelectRowUnderCursor(_lvLocal, e);

            // ---- 已忽略 ----
            var pageIgnore = new TabPage("已忽略更新") { BackColor = Color.FromArgb(247, 248, 250), Padding = new Padding(10) };
            _tabs.TabPages.Add(pageIgnore);

            var topIgnore = new Panel { Dock = DockStyle.Top, Height = 44 };
            pageIgnore.Controls.Add(topIgnore);
            _btnMakePermanent = MakeButton("转为永久忽略", 0, 6, 130, 30, Color.FromArgb(240, 240, 240), Color.Black);
            _btnUnignore = MakeButton("取消忽略", 138, 6, 110, 30, Color.FromArgb(240, 240, 240), Color.Black);
            _btnClearIgnore = MakeButton("全部清除", 256, 6, 110, 30, Color.FromArgb(240, 240, 240), Color.Black);
            topIgnore.Controls.AddRange(new Control[] { _btnMakePermanent, _btnUnignore, _btnClearIgnore });

            _lvIgnore = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = true,
                HideSelection = false,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvIgnore.Columns.Add("软件", 320);
            _lvIgnore.Columns.Add("忽略版本", 140);
            _lvIgnore.Columns.Add("类型", 120);
            _lvIgnore.Columns.Add("包标识", 260);
            pageIgnore.Controls.Add(_lvIgnore);
            _lvIgnore.BringToFront();

            // ---- 设置 ----
            var pageSet = new TabPage("设置") { BackColor = Color.FromArgb(247, 248, 250), Padding = new Padding(16) };
            _tabs.TabPages.Add(pageSet);

            // 用表格布局排字段，避免高 DPI 下按坐标摆放互相压住
            var grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 0,
                AutoSize = false,
                BackColor = Color.Transparent
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            Func<string, Label> fieldLabel = text => new Label
            {
                Text = text,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 8, 12, 8)
            };

            _numThreads = new NumericUpDown
            {
                Minimum = 4,
                Maximum = 32,
                Value = Math.Min(32, Math.Max(4, _cfg.Threads)),
                Width = 90,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 4, 0, 4)
            };
            var threadPanel = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                AutoSize = true,
                WrapContents = false,
                Margin = new Padding(0)
            };
            threadPanel.Controls.Add(_numThreads);
            threadPanel.Controls.Add(new Label
            {
                Text = "条连接同时下载（可填 4–32，默认 8）",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(10, 8, 0, 0),
                ForeColor = Color.FromArgb(120, 120, 120)
            });

            grid.RowCount += 1;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(fieldLabel("并发线程数"), 0, grid.RowCount - 1);
            grid.Controls.Add(threadPanel, 1, grid.RowCount - 1);

            _txtDir = new TextBox { Text = _cfg.DownloadDir, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 4, 0, 4) };
            var dirPanel = new TableLayoutPanel
            {
                ColumnCount = 2,
                AutoSize = true,
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                RowCount = 1
            };
            dirPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            dirPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
            var btnDir = MakeButton("选择…", 0, 0, 86, 28, Color.FromArgb(240, 240, 240), Color.Black);
            btnDir.Margin = new Padding(10, 2, 0, 2);
            btnDir.Anchor = AnchorStyles.Left;
            dirPanel.Controls.Add(_txtDir, 0, 0);
            dirPanel.Controls.Add(btnDir, 1, 0);
            btnDir.Click += (s, e) =>
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.SelectedPath = _txtDir.Text;
                    if (dlg.ShowDialog(this) == DialogResult.OK) { _txtDir.Text = dlg.SelectedPath; SaveSettings(); }
                }
            };

            grid.RowCount += 1;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(fieldLabel("下载目录"), 0, grid.RowCount - 1);
            grid.Controls.Add(dirPanel, 1, grid.RowCount - 1);

            _chkAutoOpen = new CheckBox
            {
                Text = "下载完成后自动打开安装包",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Checked = _cfg.AutoOpen,
                Margin = new Padding(0, 8, 0, 8)
            };
            grid.RowCount += 1;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(fieldLabel("下载完成"), 0, grid.RowCount - 1);
            grid.Controls.Add(_chkAutoOpen, 1, grid.RowCount - 1);

            _numDays = new NumericUpDown
            {
                Minimum = 1,
                Maximum = 365,
                Value = Math.Min(365, Math.Max(1, _cfg.CleanDays)),
                Width = 90,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 4, 0, 4)
            };
            var cleanPanel = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                AutoSize = true,
                WrapContents = false,
                Margin = new Padding(0)
            };
            var btnClean = MakeButton("立即清理过期安装包", 0, 0, 176, 28, Color.FromArgb(240, 240, 240), Color.Black);
            btnClean.Margin = new Padding(12, 2, 0, 2);
            cleanPanel.Controls.Add(_numDays);
            cleanPanel.Controls.Add(new Label
            {
                Text = "天后自动删除",
                AutoSize = true,
                Margin = new Padding(8, 8, 0, 0),
                ForeColor = Color.FromArgb(120, 120, 120)
            });
            cleanPanel.Controls.Add(btnClean);
            btnClean.Click += (s, e) =>
            {
                SaveSettings();
                _lblState.Text = Cleaner.Sweep(_cfg);
                MessageBox.Show(this, _lblState.Text, "清理完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };

            grid.RowCount += 1;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(fieldLabel("安装包保留"), 0, grid.RowCount - 1);
            grid.Controls.Add(cleanPanel, 1, grid.RowCount - 1);

            var notePanel = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                AutoSize = true,
                WrapContents = true,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 12, 0, 6)
            };
            notePanel.Controls.Add(new Label
            {
                Text = "说明：只会删除本程序下载并记录在案的安装包，不会动目录里的其他文件。",
                AutoSize = true,
                MaximumSize = new Size(760, 0),
                ForeColor = Color.FromArgb(120, 120, 120),
                Margin = new Padding(0)
            });
            var btnRow = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                AutoSize = true,
                WrapContents = false,
                Margin = new Padding(0, 8, 0, 0)
            };
            var btnImport = MakeButton("导入清单", 0, 0, 110, 30, Color.FromArgb(240, 240, 240), Color.Black);
            var btnOpenCfg = MakeButton("打开配置目录", 0, 0, 130, 30, Color.FromArgb(240, 240, 240), Color.Black);
            btnImport.Margin = new Padding(0, 0, 10, 0);
            btnImport.Click += (s, e) => ImportCustoms();
            btnOpenCfg.Click += (s, e) =>
            {
                if (!Directory.Exists(Config.DirPath)) Directory.CreateDirectory(Config.DirPath);
                Process.Start("explorer.exe", Config.DirPath);
            };
            btnRow.Controls.Add(btnImport);
            btnRow.Controls.Add(btnOpenCfg);

            _lblWinget = new Label { AutoSize = true, ForeColor = Color.FromArgb(90, 90, 90), Margin = new Padding(0, 8, 0, 0) };
            _lblCfg = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(760, 0),
                ForeColor = Color.FromArgb(90, 90, 90),
                Margin = new Padding(0, 6, 0, 0)
            };
            _lblCfg.Text = Config.ReadOnly
                ? "配置文件：写不进去（" + Config.FilePath + "），本次设置只在运行期间有效"
                : "配置文件：" + Config.FilePath + "（跟 exe 放一起，不写 AppData、不写日志）";
            notePanel.Controls.Add(btnRow);
            notePanel.Controls.Add(_lblWinget);
            notePanel.Controls.Add(_lblCfg);
            notePanel.Controls.Add(new Label
            {
                Text = "自定义清单格式：[{\"Name\":\"微信\",\"Version\":\"3.9.12\",\"Url\":\"https://...exe\",\"Sha256\":\"可选\"}]",
                AutoSize = true,
                MaximumSize = new Size(760, 0),
                ForeColor = Color.FromArgb(140, 140, 140),
                Margin = new Padding(0, 6, 0, 0)
            });

            grid.RowCount += 1;
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            grid.Controls.Add(notePanel, 0, grid.RowCount - 1);
            grid.SetColumnSpan(notePanel, 2);

            pageSet.Controls.Add(grid);

            _numThreads.ValueChanged += (s, e) => SaveSettings();
            _txtDir.Leave += (s, e) => SaveSettings();
            _chkAutoOpen.CheckedChanged += (s, e) => SaveSettings();
            _numDays.ValueChanged += (s, e) => SaveSettings();

            // ---- 底部进度 ----
            // 页签和底栏都按实际尺寸摆，不再用 Dock：之前 Dock 让页签占满整窗，底栏压在页签最下面，
            // 各页底部的按钮就被底栏盖住了。
            var footer = new Panel { Height = 62, BackColor = Color.FromArgb(252, 252, 253) };
            Controls.Add(footer);
            footer.BringToFront();

            Action layoutMain = () =>
            {
                int h = ClientSize.Height;
                int w = ClientSize.Width;
                _tabs.SetBounds(0, 0, w, Math.Max(120, h - 62));
                footer.SetBounds(0, Math.Max(0, h - 62), w, 62);
            };
            Resize += (s, e) => layoutMain();
            layoutMain();

            _pb = new ProgressBar { Location = new Point(12, 8), Width = 1000, Height = 16, Maximum = 100, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            _lblState = new Label { Location = new Point(12, 30), AutoSize = false, Width = 700, Height = 24, Text = "就绪", ForeColor = Color.FromArgb(80, 80, 80), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            _lblSpeed = new Label { Location = new Point(720, 30), Width = 290, Height = 24, TextAlign = ContentAlignment.TopRight, ForeColor = Color.FromArgb(0, 120, 215), Anchor = AnchorStyles.Top | AnchorStyles.Right };
            footer.Controls.AddRange(new Control[] { _pb, _lblState, _lblSpeed });
            footer.Resize += (s, e) =>
            {
                _pb.Width = footer.Width - 24;
                _lblSpeed.Left = footer.Width - 302;
            };

            // 事件
            _btnSearch.Click += (s, e) => DoSearch();
            _txtSearch.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; DoSearch(); } };
            _btnDownload.Click += (s, e) => DoDownload();
            _btnCompare.Click += (s, e) => DoCompare();
            _btnIgnoreOnce.Click += (s, e) => DoIgnore(false);
            _btnIgnoreAll.Click += (s, e) => DoIgnore(true);
            _btnCustomUrl.Click += (s, e) => DoCustomUrl();
            _btnShowUpdates.Click += (s, e) => ShowUpdateList();
            _btnRefreshLocal.Click += (s, e) => LoadLocal();
            _btnCheckUpdate.Click += (s, e) => DoCheckUpdates();
            _btnMakePermanent.Click += (s, e) => DoMakePermanent();
            _btnUnignore.Click += (s, e) => DoUnignore();
            _btnClearIgnore.Click += (s, e) =>
            {
                if (MessageBox.Show(this, "确定清空所有忽略记录？", "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    _cfg.Ignores.Clear();
                    _cfg.Save();
                    FillIgnoreList();
                }
            };

            _timer = new System.Windows.Forms.Timer { Interval = 400 };
            _timer.Tick += (s, e) => OnTick();

            _tabs.SelectedIndex = 1;   // 启动时仍停在软件库（有自动检测结果那页）
            FormClosing += (s, e) => SaveSettings();
        }

        private static Button MakeButton(string text, int x, int y, int w, int h, Color back, Color fore)
        {
            var btn = new Button
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(w, h),
                FlatStyle = FlatStyle.System,
                BackColor = back,
                ForeColor = fore
            };
            return btn;
        }

        private void SaveSettings()
        {
            if (_numThreads == null) return;
            try
            {
                _cfg.Threads = Math.Min(32, Math.Max(4, (int)_numThreads.Value));
                _cfg.DownloadDir = _txtDir.Text.Trim();
                _cfg.AutoOpen = _chkAutoOpen.Checked;
                _cfg.CleanDays = (int)_numDays.Value;
                _cfg.Save();
            }
            catch (Exception ex)
            {
                Log.Write("保存设置失败：" + ex.Message);
            }
        }

        // ---------- 本地软件 ----------
        private void LoadLocal()
        {
            Cursor = Cursors.WaitCursor;
            try
            {
                _local = Inventory.Scan();
                _localMap = new Dictionary<string, LocalApp>();
                foreach (var app in _local)
                {
                    string key = Utils.Norm(app.Name);
                    if (!_localMap.ContainsKey(key)) _localMap[key] = app;
                }
                _lvLocal.BeginUpdate();
                _lvLocal.Items.Clear();
                foreach (var app in _local)
                {
                    var item = new ListViewItem(app.Name);
                    item.SubItems.Add(app.Version);
                    item.SubItems.Add("—");
                    item.SubItems.Add("未检查");
                    item.SubItems.Add(app.Publisher);
                    item.SubItems.Add(app.Location);
                    item.Tag = app;
                    _lvLocal.Items.Add(item);
                }
                _lvLocal.EndUpdate();
                _lblState.Text = "本机已装软件：" + _local.Count + " 个";
            }
            finally
            {
                Cursor = Cursors.Default;
            }

            // 后台补齐 winget 的 包标识→版本 映射，用于中文名软件对上英文包标识。
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    _wingetLocalCache = Winget.LocalList();
                    if (IsHandleCreated) BeginInvoke(new Action(ApplyWingetLocal));
                }
                catch (Exception ex)
                {
                    Log.Write("读取 winget 已装清单失败：" + ex.Message);
                }
            });
        }

        private LocalApp MatchLocal(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string key = Utils.Norm(name);
            if (_localMap.ContainsKey(key)) return _localMap[key];
            return null;
        }

        /// <summary>按包标识优先匹配本机版本，退回按名称匹配。</summary>
        /// <param name="row">目录里的一行软件信息。</param>
        /// <returns>匹配到的本机软件；未安装时返回 null。</returns>
        private LocalApp MatchLocal(SoftInfo row)
        {
            if (row == null) return null;
            if (!string.IsNullOrEmpty(row.Id))
            {
                LocalApp byId;
                if (_localById.TryGetValue(row.Id, out byId)) return byId;
                foreach (var kv in _localById)
                {
                    if (kv.Key.StartsWith(row.Id + ".", StringComparison.OrdinalIgnoreCase)
                        || row.Id.StartsWith(kv.Key + ".", StringComparison.OrdinalIgnoreCase))
                        return kv.Value;
                }
            }
            var direct = MatchLocal(row.DisplayName ?? row.Name);
            if (direct != null) return direct;

            // 商店里的名字常带后缀（微信电脑版 / WPS Office 2023），本机装的是短名，做一次带容差的包含匹配
            string key = Utils.Norm(Utils.CleanName(row.DisplayName ?? row.Name));
            if (key.Length < 2) return null;
            foreach (var kv in _localMap)
            {
                string lk = Utils.Norm(Utils.CleanName(kv.Value.Name));
                if (lk.Length < 2) continue;
                if (lk == key) return kv.Value;
                if ((lk.Contains(key) || key.Contains(lk)) && Math.Abs(lk.Length - key.Length) <= 4) return kv.Value;
            }
            return null;
        }

        /// <summary>把后台读到的 winget 已装清单并进本机索引，刷新本机状态与主页的可更新列表。</summary>
        private void ApplyWingetLocal()
        {
            var list = _wingetLocalCache;
            if (list == null) return;
            if (list.Count == 0)
            {
                if (!_searching)
                {
                    _libRows = new List<SoftInfo>();
                    FillLib();
                    _lblState.Text = "自动检测没取到 winget 清单：仍会用联想库比对，也可点「已安装软件」页的「重新检测全部更新」重试";
                }
                StartLenovoScan();
                if (!_wingetRetried)
                {
                    // winget 偶尔撞上自己的源锁返回空清单，隔几秒再补一次，避免整页只剩联想库
                    _wingetRetried = true;
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        System.Threading.Thread.Sleep(4000);
                        try
                        {
                            var again = Winget.LocalList();
                            if (again.Count > 0)
                            {
                                _wingetLocalCache = again;
                                if (IsHandleCreated) BeginInvoke(new Action(ApplyWingetLocal));
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Write("补读 winget 清单失败：" + ex.Message);
                        }
                    });
                }
                return;
            }

            _localById.Clear();
            _wlByName.Clear();
            foreach (var e in list)
            {
                string name = e.Name ?? "";
                string key = Utils.Norm(name);
                LocalApp reg = (key.Length > 0 && _localMap.ContainsKey(key)) ? _localMap[key] : null;
                var app = new LocalApp
                {
                    Name = name,
                    Version = string.IsNullOrEmpty(e.Version) ? (reg != null ? reg.Version : "") : e.Version,
                    Publisher = reg != null ? reg.Publisher : "",
                    Location = reg != null ? reg.Location : ""
                };
                _localById[e.Id] = app;
                if (key.Length > 0)
                {
                    if (!_localMap.ContainsKey(key)) _localMap[key] = app;
                    if (!_wlByName.ContainsKey(key)) _wlByName[key] = new List<WingetLocal>();
                    _wlByName[key].Add(e);
                }
            }
            RefreshLocalStatus();
            BuildUpdateRows();
            if (!_searching) ShowUpdateList();
            StartDeepScan();
            StartLenovoScan();
        }

        /// <summary>给「已安装软件」列表补上最新版本与状态两列。</summary>
        private void RefreshLocalStatus()
        {
            _lvLocal.BeginUpdate();
            foreach (ListViewItem item in _lvLocal.Items)
            {
                var app = item.Tag as LocalApp;
                if (app == null) continue;
                string status, catalog;
                JudgeLocal(app, out status, out catalog);
                item.SubItems[2].Text = catalog;
                item.SubItems[3].Text = status;
            }
            _lvLocal.EndUpdate();
        }

        /// <summary>判断某个本机软件在 winget 目录里的状态。</summary>
        /// <param name="app">本机软件。</param>
        /// <param name="status">输出的状态文字。</param>
        /// <param name="catalogVersion">输出的目录最新版本。</param>
        private void JudgeLocal(LocalApp app, out string status, out string catalogVersion)
        {
            catalogVersion = "—";
            string key = Utils.Norm(app.Name);
            var cands = _wlByName.ContainsKey(key) ? _wlByName[key] : null;
            if (cands == null || cands.Count == 0)
            {
                status = "目录未收录";
                return;
            }
            var pick = cands.FirstOrDefault(c => Utils.CompareVer(c.Version, app.Version) == 0);
            if (pick == null) pick = cands[0];
            if (!string.IsNullOrEmpty(pick.Available))
            {
                catalogVersion = pick.Available;
                status = "可更新 " + pick.Version + " → " + pick.Available;
            }
            else
            {
                catalogVersion = string.IsNullOrEmpty(pick.Version) ? "—" : pick.Version;
                status = "已是最新";
            }
        }

        /// <summary>判断某个本机软件是否需要再到目录里按名字逐个比对（winget 把它当未知包或干脆没收录）。</summary>
        /// <param name="app">本机软件。</param>
        /// <returns>需要深度比对时返回 true。</returns>
        private bool NeedsDeepCheck(LocalApp app)
        {
            string key = Utils.Norm(app.Name);
            var cands = _wlByName.ContainsKey(key) ? _wlByName[key] : null;
            if (cands == null || cands.Count == 0) return true;
            foreach (var c in cands)
            {
                if (!c.Id.StartsWith("ARP\\", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        /// <summary>后台逐个按名字到 winget 目录里比对，补上 ARP 未知包的真实版本。</summary>
        private void StartDeepScan()
        {
            if (_deepScanning || !Winget.Available || !IsHandleCreated) return;
            var targets = new List<LocalApp>();
            foreach (var app in _local)
            {
                if (NeedsDeepCheck(app)) targets.Add(app);
                if (targets.Count >= 60) break;
            }
            if (targets.Count == 0) return;

            _deepScanning = true;
            _lblState.Text = "自动检测：正在逐个比对目录（" + targets.Count + " 个未识别包）…";
            System.Threading.Tasks.Task.Run(() =>
            {
                int hitCount = 0, missCount = 0;
                foreach (var app in targets)
                {
                    try
                    {
                        var hit = Winget.FindCatalog(app.Name);
                        if (hit != null)
                        {
                            SoftInfo row = hit;
                            hitCount++;
                            BeginInvoke(new Action(() => ApplyDeepHit(app, row)));
                        }
                        else
                        {
                            missCount++;
                            BeginInvoke(new Action(() => MarkNotInCatalog(app)));
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Write("深度比对失败 " + app.Name + "：" + ex.Message);
                    }
                    System.Threading.Thread.Sleep(200);
                }
                BeginInvoke(new Action(() =>
                {
                    _deepScanning = false;
                    if (!_searching) ShowUpdateList();
                    _lblState.Text = "自动检测完成：本机 " + _updateRows.Count + " 个软件可更新（联想库命中 "
                        + _lenovoHitCount + " 个，winget 目录认得 " + hitCount + " 个）";
                }));
            });
        }

        /// <summary>把一次深度比对的结果写回本机行，并参与主页可更新列表。</summary>
        /// <param name="app">本机软件。</param>
        /// <param name="hit">目录里对应的包。</param>
        private void ApplyDeepHit(LocalApp app, SoftInfo hit)
        {
            if (hit == null || string.IsNullOrEmpty(hit.Version)) return;
            var item = FindLocalItem(app);
            int cmp = Utils.CompareVer(app.Version, hit.Version);
            if (cmp == -2)
            {
                // 本机版本读不到，不敢判更新
                if (item != null) item.SubItems[3].Text = "版本无法比对";
                return;
            }
            if (item != null)
            {
                item.SubItems[2].Text = hit.Version;
                item.SubItems[3].Text = cmp < 0 ? "可更新 " + app.Version + " → " + hit.Version
                    : (cmp == 0 ? "已是最新" : "本地更新");
            }
            if (cmp < 0)
            {
                _localById[hit.Id] = app;
                if (!_updateRows.Any(r => r.Id == hit.Id))
                {
                    _updateRows.Add(new SoftInfo { Name = app.Name, DisplayName = app.Name, Id = hit.Id, Version = hit.Version, Source = "winget" });
                }
            }
        }

        /// <summary>本机行在目录里查无此包。</summary>
        /// <param name="app">本机软件。</param>
        private void MarkNotInCatalog(LocalApp app)
        {
            string key = Utils.Norm(app.Name);
            // winget 已把它当本机软件列出来（哪怕只是 ARP 未知包），说明目录里认得，不要退化成「未收录」
            if (_wlByName.ContainsKey(key) && _wlByName[key].Count > 0) return;
            var item = FindLocalItem(app);
            if (item != null) item.SubItems[3].Text = "目录未收录";
        }

        /// <summary>按 Tag 找「已安装软件」里对应的行。</summary>
        /// <param name="app">本机软件。</param>
        /// <returns>对应的行；找不到时返回 null。</returns>
        private ListViewItem FindLocalItem(LocalApp app)
        {
            foreach (ListViewItem item in _lvLocal.Items)
            {
                if (ReferenceEquals(item.Tag, app)) return item;
            }
            return null;
        }

        /// <summary>把已装清单里带可用版本的条目整理成主页的「可更新」列表。</summary>
        private void BuildUpdateRows()
        {
            var rows = new List<SoftInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _wlByName)
            {
                foreach (var e in kv.Value)
                {
                    if (string.IsNullOrEmpty(e.Available)) continue;
                    if (!Regex.IsMatch(e.Available, @"^\d")) continue;
                    if (!seen.Add(e.Id)) continue;
                    // 忽略过的不要出现在可更新列表里（按名字判断，联想库和 winget 是同一个软件）
                    if (_cfg.Ignores.Any(i => IgnoreHits(i, e.Id, e.Name, e.Available))) continue;
                    rows.Add(new SoftInfo { Name = e.Name, DisplayName = e.Name, Id = e.Id, Version = e.Available, Source = "winget" });
                }
            }
            foreach (var row in _lenovoHits.Values)
            {
                if (!seen.Add(row.Id)) continue;
                if (_cfg.Ignores.Any(i => IgnoreHits(i, row.Id, row.DisplayName ?? row.Name, row.Version))) continue;
                rows.Add(row);
            }

            // 同一个软件两个来源都命中时只留联想库的（它的直链一定拿得到）
            var lenovoNames = new HashSet<string>(
                rows.Where(r => r.Source == "联想库").Select(r => Utils.Norm(Utils.CleanName(r.Name))),
                StringComparer.OrdinalIgnoreCase);
            rows.RemoveAll(r => r.Source == "winget" && r.Name != null
                && lenovoNames.Contains(Utils.Norm(Utils.CleanName(r.Name))));

            _updateRows = rows
                .OrderBy(r => r.Source == "联想库" ? 0 : 1)
                .ThenBy(r => r.Name, StringComparer.CurrentCulture)
                .ToList();
        }

        /// <summary>按软件名到联想库（火绒同源）里找最匹配的一个条目。</summary>
        /// <param name="name">本机软件显示名。</param>
        /// <returns>库里的条目；找不到时返回 null。</returns>
        public static SoftInfo MatchLenovoCatalog(string name)
        {
            string key = Utils.Norm(Utils.CleanName(name ?? ""));
            if (key.Length < 2) return null;
            var found = LenovoStore.Search(Utils.CleanName(name));
            SoftInfo best = null;
            int bestDiff = 999;
            foreach (var f in found)
            {
                string fk = Utils.Norm(Utils.CleanName(f.Name));
                if (fk.Length < 2) continue;
                if (fk == key) return f;
                if (!fk.Contains(key) && !key.Contains(fk)) continue;
                int diff = Math.Abs(fk.Length - key.Length);
                if (diff > 5) continue;
                if (diff < bestDiff) { bestDiff = diff; best = f; }
            }
            return best;
        }

        /// <summary>后台拿联想库逐个比对本机软件，补上 winget 覆盖不到的国产软件版本。</summary>
        private void StartLenovoScan()
        {
            if (_lenovoScanning || !IsHandleCreated) return;
            var targets = new List<LocalApp>();
            foreach (var app in _local)
            {
                if (string.IsNullOrWhiteSpace(app.Name)) continue;
                targets.Add(app);
            }
            if (targets.Count == 0) return;

            _lenovoScanning = true;
            _lblState.Text = "自动检测：正在用联想库（火绒同源）比对 " + targets.Count + " 个本机软件…";
            System.Threading.Tasks.Task.Run(() =>
            {
                int hitCount = 0;
                foreach (var app in targets)
                {
                    try
                    {
                        var hit = MatchLenovoCatalog(app.Name);
                        if (hit != null && !string.IsNullOrEmpty(hit.Version))
                        {
                            hitCount++;
                            BeginInvoke(new Action(() => ApplyLenovoHit(app, hit)));
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Write("联想库比对失败 " + app.Name + "：" + ex.Message);
                    }
                    System.Threading.Thread.Sleep(120);
                }
                BeginInvoke(new Action(() =>
                {
                    _lenovoScanning = false;
                    _lenovoHitCount = hitCount;
                    if (!_searching) ShowUpdateList();
                    _lblState.Text = "自动检测完成：本机 " + _updateRows.Count + " 个软件可更新（联想库命中 " + hitCount + " 个）";
                }));
            });
        }

        /// <summary>把一次联想库比对结果写回本机行，并在版本更高时并入主页可更新列表。</summary>
        /// <param name="app">本机软件。</param>
        /// <param name="hit">库里的条目。</param>
        private void ApplyLenovoHit(LocalApp app, SoftInfo hit)
        {
            if (hit == null || string.IsNullOrEmpty(hit.Version)) return;
            int cmp = Utils.CompareVer(app.Version, hit.Version);
            var item = FindLocalItem(app);
            if (item != null && cmp != -2)
            {
                item.SubItems[2].Text = hit.Version;
                if (cmp < 0) item.SubItems[3].Text = "可更新 " + app.Version + " → " + hit.Version;
                else if (cmp == 0 && !string.IsNullOrEmpty(app.Version)) item.SubItems[3].Text = "已是最新";
            }
            MergeLenovoHit(app, hit);
        }

        /// <summary>把联想库命中里版本更高的条目并入主页可更新列表（按时间节流刷新）。</summary>
        /// <param name="app">本机软件。</param>
        /// <param name="hit">库里的条目。</param>
        private void MergeLenovoHit(LocalApp app, SoftInfo hit)
        {
            if (hit == null || string.IsNullOrEmpty(hit.Version)) return;
            int cmp = Utils.CompareVer(app.Version, hit.Version);
            if (cmp >= 0 || string.IsNullOrEmpty(app.Version)) return;
            _localById[hit.Id] = app;
            hit.Name = app.Name;
            hit.DisplayName = app.Name;
            _lenovoHits[hit.Id] = hit;
            BuildUpdateRows();
            if (!_searching && (DateTime.Now - _lastLibRefresh).TotalSeconds > 1.5)
            {
                _lastLibRefresh = DateTime.Now;
                ShowUpdateList();
            }
        }

        /// <summary>把主页列表切成「可更新软件」并刷新。</summary>
        private void ShowUpdateList()
        {
            _searching = false;
            _libRows = _updateRows;
            FillLib();
            _lblState.Text = _updateRows.Count > 0
                ? "自动检测：本机有 " + _updateRows.Count + " 个软件可更新（选中后点「下载安装」）"
                : "自动检测：本机软件都已是最新（也可以直接搜名字下新软件）";
        }

        /// <summary>自检用：把指定标签页渲染成图片，检查排版有没有互相压住。</summary>
        /// <param name="index">标签页序号（0 下载，1 软件库，2 已安装，3 已忽略，4 设置）。</param>
        /// <param name="path">图片输出路径。</param>
        public void ProbePage(int index, string path)
        {
            ProbePage(index, path, 1200);
        }

        /// <summary>自检用：同上，但可以指定等待时间，用来等自动检测跑完。</summary>
        /// <param name="index">标签页序号。</param>
        /// <param name="path">图片输出路径。</param>
        /// <param name="waitMs">渲染前等待毫秒数。</param>
        public void ProbePage(int index, string path, int waitMs)
        {
            Show();
            _tabs.SelectedIndex = Math.Min(_tabs.TabPages.Count - 1, Math.Max(0, index));
            Application.DoEvents();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitMs) { Application.DoEvents(); System.Threading.Thread.Sleep(80); }
            Application.DoEvents();
            using (var bmp = new Bitmap(ClientSize.Width, ClientSize.Height))
            {
                DrawToBitmap(bmp, new Rectangle(0, 0, ClientSize.Width, ClientSize.Height));
                bmp.Save(path);
            }
        }

        // ---------- 软件库搜索 ----------
        /// <summary>
        /// 界面级自检：沿真实界面路径装载本地目录、执行搜索、刷新忽略列表，把结果写入报告。
        /// </summary>
        /// <param name="keyword">搜索关键词。</param>
        /// <param name="reportPath">报告输出文件的绝对路径。</param>
        public void ProbeGui(string keyword, string reportPath)
        {
            var sb = new StringBuilder();
            _wingetLocalCache = Winget.LocalList();
            sb.AppendLine("winget 已装清单解析条数：" + (_wingetLocalCache == null ? -1 : _wingetLocalCache.Count));
            LoadLocal();
            ApplyWingetLocal();
            sb.AppendLine("按包标识索引条数：" + _localById.Count + "  可更新条目数：" + _updateRows.Count);
            for (int i = 0; i < _updateRows.Count && i < 6; i++)
                sb.AppendLine("  可更新：" + _updateRows[i].Name + " → " + _updateRows[i].Version + " [" + _updateRows[i].Id + "]");
            sb.AppendLine("本地列表行数：" + _lvLocal.Items.Count + "  状态栏：" + _lblState.Text);
            int shownLocal = 0;
            foreach (ListViewItem it in _lvLocal.Items)
            {
                if (shownLocal++ >= 8) break;
                sb.AppendLine("  本机 " + it.Text + " | " + it.SubItems[1].Text + " | 目录 " + it.SubItems[2].Text + " | " + it.SubItems[3].Text);
            }

            _txtSearch.Text = keyword;
            DoSearch();
            sb.AppendLine("搜索「" + keyword + "」行数：" + _lvLib.Items.Count + "  状态栏：" + _lblState.Text);
            int shown = 0;
            foreach (ListViewItem it in _lvLib.Items)
            {
                if (shown++ >= 5) break;
                sb.AppendLine("  " + it.Text + " | 目录 " + it.SubItems[1].Text + " | 本地 " + it.SubItems[2].Text
                    + " | " + it.SubItems[3].Text + " | " + it.SubItems[4].Text + " | " + it.SubItems[5].Text);
            }

            FillIgnoreList();
            sb.AppendLine("忽略列表行数：" + _lvIgnore.Items.Count);
            sb.AppendLine("版本比较：3.9.12.57 vs 3.9.12 → " + Utils.CompareVer("3.9.12.57", "3.9.12")
                + "；1.2.3 vs 1.10.0 → " + Utils.CompareVer("1.2.3", "1.10.0")
                + "；空 vs 1.0 → " + Utils.CompareVer("", "1.0"));

            File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        }

        /// <summary>
        /// 深度比对自检：把 winget 认不出的本机软件逐个按名字到目录里查，输出命中与未命中清单。
        /// </summary>
        /// <param name="reportPath">报告输出文件的绝对路径。</param>
        public void ProbeDeep(string reportPath)
        {
            var sb = new StringBuilder();
            _wingetLocalCache = Winget.LocalList();
            LoadLocal();
            ApplyWingetLocal();
            sb.AppendLine("本机软件：" + _local.Count + "  清单条目：" + (_wingetLocalCache == null ? 0 : _wingetLocalCache.Count));

            int hits = 0, misses = 0;
            foreach (var app in _local)
            {
                if (!NeedsDeepCheck(app)) continue;
                SoftInfo hit = null;
                try { hit = Winget.FindCatalog(app.Name); }
                catch (Exception ex) { sb.AppendLine("查询异常 " + app.Name + "：" + ex.Message); }
                if (hit == null)
                {
                    misses++;
                    sb.AppendLine("未收录 | " + app.Name);
                }
                else
                {
                    hits++;
                    int cmp = Utils.CompareVer(app.Version, hit.Version);
                    sb.AppendLine("命中 " + (cmp < 0 ? "可更新" : (cmp == 0 ? "最新" : "本地更新"))
                        + " | " + app.Name + " 本机 " + app.Version + " → 目录 " + hit.Name + " " + hit.Version + " [" + hit.Id + "]");
                }
            }
            sb.AppendLine("汇总：命中 " + hits + " 个，未收录 " + misses + " 个");
            File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        }

        /// <summary>验证「右键更新」用的解析链：本机名 → 目录包 → 安装直链。</summary>
        /// <param name="names">要试的软件名，逗号分隔。</param>
        /// <param name="reportPath">报告输出文件的绝对路径。</param>
        public void ProbeResolve(string names, string reportPath)
        {
            var sb = new StringBuilder();
            foreach (var raw in names.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = raw.Trim();
                if (name.Length == 0) continue;
                SoftInfo alt = null;
                try { alt = Winget.FindCatalog(name); }
                catch (Exception ex) { sb.AppendLine(name + " → 查询异常：" + ex.Message); continue; }
                if (alt == null)
                {
                    sb.AppendLine(name + " → 目录无此包");
                    continue;
                }
                sb.AppendLine(name + " → 目录包 " + alt.Name + " [" + alt.Id + "] 目录版本 " + alt.Version);
                var detail = Winget.Show(alt.Id);
                sb.AppendLine("    直链：" + (detail == null || string.IsNullOrEmpty(detail.Url) ? "取不到" : detail.Url));
                if (detail != null) sb.AppendLine("    显示名：" + detail.DisplayName + "  哈希：" + detail.Sha256);
            }
            File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        }

        /// <summary>自检用：只走联想库（火绒同源）按名字查找、取版本与直链。</summary>
        /// <param name="names">逗号分隔的软件名。</param>
        /// <param name="reportPath">报告输出文件的绝对路径。</param>
        public void ProbeLenovo(string names, string reportPath)
        {
            var sb = new StringBuilder();
            foreach (var raw in names.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = raw.Trim();
                if (name.Length == 0) continue;
                try
                {
                    var search = LenovoStore.Search(name);
                    sb.AppendLine(name + " 搜索命中 " + search.Count + " 个");
                    foreach (var s in search.Take(3)) sb.AppendLine("    " + s.Name + " [" + s.Id + "] 库版本 " + s.Version);
                    var hit = MatchLenovoCatalog(name);
                    if (hit == null) { sb.AppendLine("    严格比对：无"); continue; }
                    sb.AppendLine("    严格比对 → " + hit.Name + " [" + hit.Id + "] 库版本 " + hit.Version);
                    var id = hit.Id.Substring("lenovo:".Length);
                    var detail = LenovoStore.Detail(id);
                    if (detail != null) sb.AppendLine("    详情版本 " + detail.Version);
                    var url = LenovoStore.DownloadUrl(id);
                    sb.AppendLine("    直链：" + (url.Length == 0 ? "取不到" : url));
                }
                catch (Exception ex)
                {
                    sb.AppendLine(name + " → 异常：" + ex.Message);
                }
            }
            File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        }

        /// <summary>自检用：从联想库解析直链后用指定线程数真下载一次，报告速度与文件大小。</summary>
        /// <param name="name">软件名。</param>
        /// <param name="reportPath">报告输出文件的绝对路径。</param>
        /// <param name="threads">并发线程数。</param>
        public void ProbeDownload(string name, string reportPath, int threads)
        {
            var sb = new StringBuilder();
            var hit = MatchLenovoCatalog(name);
            if (hit == null) { File.WriteAllText(reportPath, "仓库无此软件：" + name, new UTF8Encoding(false)); return; }
            var id = hit.Id.Substring("lenovo:".Length);
            var url = LenovoStore.DownloadUrl(id);
            sb.AppendLine(name + " → " + hit.Name + " [" + hit.Id + "] 库版本 " + hit.Version);
            sb.AppendLine("直链：" + url);
            if (url.Length == 0) { File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false)); return; }

            var dir = Path.Combine(Path.GetTempPath(), "faststore8_ln");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "test_" + id + ".exe");
            var dl = new Downloader();
            var sw = Stopwatch.StartNew();
            dl.Start(url, file, threads);
            while (!dl.Finished && sw.Elapsed.TotalSeconds < 400)
            {
                System.Threading.Thread.Sleep(500);
                if (!string.IsNullOrEmpty(dl.Error)) break;
            }
            sw.Stop();
            sb.AppendLine("结果：" + (string.IsNullOrEmpty(dl.Error) ? "完成" : "失败 " + dl.Error));
            sb.AppendLine("大小：" + (File.Exists(file) ? new FileInfo(file).Length + " 字节 / 头标 " + dl.TotalSize : "无文件"));
            sb.AppendLine("耗时：" + sw.Elapsed.TotalSeconds.ToString("N1") + " 秒，均速 " + Utils.SizeText((long)(dl.Done / Math.Max(1, sw.Elapsed.TotalSeconds))) + "/s");
            sb.AppendLine("Range 支持：" + dl.RangeOk);
            File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        }

        /// <summary>自检用：下载到一半暂停，看是否真的停流，再继续到完成。</summary>
        /// <param name="name">软件名。</param>
        /// <param name="reportPath">报告输出文件的绝对路径。</param>
        /// <param name="threads">并发线程数。</param>
        public void ProbePause(string name, string reportPath, int threads)
        {
            var sb = new StringBuilder();
            var hit = MatchLenovoCatalog(name);
            if (hit == null) { File.WriteAllText(reportPath, "仓库无此软件：" + name, new UTF8Encoding(false)); return; }
            var id = hit.Id.Substring("lenovo:".Length);
            var url = LenovoStore.DownloadUrl(id);
            if (url.Length == 0) { File.WriteAllText(reportPath, "取不到直链：" + name, new UTF8Encoding(false)); return; }

            var dir = Path.Combine(Path.GetTempPath(), "faststore8_pause");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "test_" + id + ".exe");

            var dl = new Downloader();
            var sw = Stopwatch.StartNew();
            dl.Start(url, file, threads);

            // 下到 30MB 左右再暂停
            while (dl.Done < 30L * 1048576L && sw.Elapsed.TotalSeconds < 60 && string.IsNullOrEmpty(dl.Error)) Thread.Sleep(300);
            Thread.Sleep(400);
            long mark = dl.Done;
            long beforeKick = 0;
            sb.AppendLine("暂停点：" + Utils.SizeText(mark) + "，耗时 " + sw.Elapsed.TotalSeconds.ToString("N1") + " 秒");
            dl.Pause();
            Thread.Sleep(1500);
            beforeKick = dl.Done;
            Thread.Sleep(3500);
            sb.AppendLine("暂停后 3.5 秒内增量：" + (dl.Done - beforeKick) + " 字节（理想为 0）");
            sb.AppendLine("暂停状态：" + dl.Paused + " / " + dl.Status);

            sw.Restart();
            dl.Resume();
            var resumeSw = Stopwatch.StartNew();
            while (!dl.Finished && string.IsNullOrEmpty(dl.Error) && resumeSw.Elapsed.TotalSeconds < 300) Thread.Sleep(500);
            sb.AppendLine("继续后结果：" + (dl.Finished ? "完成" : (string.IsNullOrEmpty(dl.Error) ? "超时" : "失败 " + dl.Error)));
            sb.AppendLine("继续耗时：" + resumeSw.Elapsed.TotalSeconds.ToString("N1") + " 秒");
            sb.AppendLine("大小：" + (File.Exists(file) ? new FileInfo(file).Length + " 字节 / 头标 " + dl.TotalSize : "无文件"));
            File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        }

        /// <summary>自检用：在「下载」页塞一个真实任务，渲染成图片检查排版，并等它下完验证收尾。</summary>
        /// <param name="pngPath">图片输出路径。</param>
        public void ProbeDownloadWindow(string pngPath)
        {
            Show();
            Application.DoEvents();

            var hit = MatchLenovoCatalog("Motrix");
            if (hit == null) return;
            var id = hit.Id.Substring("lenovo:".Length);
            var url = LenovoStore.DownloadUrl(id);
            if (url.Length == 0) return;

            var dir = Path.Combine(Path.GetTempPath(), "faststore8_ui");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "Motrix.exe");

            bool autoOpen = _cfg.AutoOpen;
            _cfg.AutoOpen = false;   // 自检时别真把安装包弹起来
            _dc.Add("Motrix", url, file, "");
            RefreshDownloadList();
            _tabs.SelectedIndex = 0;
            _timer.Start();

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 8) { Application.DoEvents(); Thread.Sleep(50); }
            using (var bmp = new Bitmap(ClientSize.Width, ClientSize.Height))
            {
                DrawToBitmap(bmp, new Rectangle(0, 0, ClientSize.Width, ClientSize.Height));
                bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
            }

            var trace = new StringBuilder();
            int nextMark = 8;
            while (sw.Elapsed.TotalSeconds < 150)
            {
                var d = _dc.Latest();
                if (d == null) break;
                if (sw.Elapsed.TotalSeconds >= nextMark)
                {
                    nextMark += 3;
                    trace.AppendLine("t=" + (int)sw.Elapsed.TotalSeconds + "s done=" + Utils.SizeText(d.Done)
                        + " total=" + Utils.SizeText(d.TotalSize) + " status=" + d.Status);
                }
                if (d.Finished || d.Cancelled || !string.IsNullOrEmpty(d.Error)) break;
                Application.DoEvents();
                Thread.Sleep(200);
            }
            var dl = _dc.Latest();
            var settle = Stopwatch.StartNew();
            while (settle.Elapsed.TotalSeconds < 2) { Application.DoEvents(); Thread.Sleep(50); }

            var sb = new StringBuilder();
            sb.AppendLine("状态：" + (dl == null ? "无任务" : dl.Status));
            sb.AppendLine("完成：" + (dl != null && dl.Finished));
            sb.AppendLine("已取消：" + (dl != null && dl.Cancelled));
            sb.AppendLine("错误：" + (dl == null ? "" : dl.Error));
            sb.AppendLine("文件：" + file + "  存在 " + File.Exists(file) + "  大小 " + (File.Exists(file) ? new FileInfo(file).Length.ToString() : "-"));
            sb.AppendLine("分片目录残留：" + Directory.Exists(file + ".8dl"));
            sb.AppendLine("历史条数：" + _cfg.History.Count);
            sb.AppendLine(trace.ToString());
            File.WriteAllText(pngPath + ".txt", sb.ToString(), new UTF8Encoding(false));
            _cfg.AutoOpen = autoOpen;
        }
        private void DoSearch()
        {
            string kw = _txtSearch.Text.Trim();
            if (kw.Length == 0)
            {
                ShowUpdateList();
                return;
            }
            _searching = true;
            _btnSearch.Enabled = false;
            _btnSearch.Text = "搜索中";
            Cursor = Cursors.WaitCursor;
            try
            {
                var found = new List<SoftInfo>();
                try
                {
                    found.AddRange(LenovoStore.Search(kw));
                }
                catch (Exception ex)
                {
                    Log.Write("联想库搜索失败：" + ex.Message);
                }
                int lenovoCount = found.Count;
                var names = new HashSet<string>(found.Select(f => Utils.Norm(Utils.CleanName(f.Name))), StringComparer.OrdinalIgnoreCase);
                foreach (var w in Winget.Search(kw))
                {
                    string k = Utils.Norm(Utils.CleanName(w.Name));
                    if (k.Length > 0 && !names.Add(k)) continue;
                    found.Add(w);
                }
                foreach (var c in _cfg.Customs.Where(c => c.Name.IndexOf(kw, StringComparison.CurrentCultureIgnoreCase) >= 0))
                {
                    found.Insert(0, new SoftInfo
                    {
                        Name = c.Name,
                        Id = c.Id ?? ("custom:" + Utils.Norm(c.Name)),
                        Version = c.Version,
                        Url = c.Url,
                        Sha256 = c.Sha256,
                        DisplayName = c.Name,
                        Source = "自定义"
                    });
                }
                _libRows = found;
                FillLib();
                _lblState.Text = found.Count == 0
                    ? "没搜到「" + kw + "」，换个说法，或用「自定义下载地址」"
                    : "找到 " + found.Count + " 个结果（联想库/火绒同源 " + lenovoCount + " 个）";
            }
            catch (Exception ex)
            {
                _lblState.Text = "搜索失败：" + ex.Message;
            }
            finally
            {
                _btnSearch.Enabled = true;
                _btnSearch.Text = "搜索";
                Cursor = Cursors.Default;
            }
        }

        private void FillLib()
        {
            _lvLib.BeginUpdate();
            _lvLib.Items.Clear();
            foreach (var row in _libRows.Take(120))
            {
                var local = MatchLocal(row);
                var item = new ListViewItem(row.Name);
                item.SubItems.Add(row.Version);
                item.SubItems.Add(local == null ? "—" : local.Version);
                item.SubItems.Add(StateText(row, local));
                item.SubItems.Add(row.Source ?? "winget");
                item.SubItems.Add(row.Id);
                item.Tag = row;
                _lvLib.Items.Add(item);
            }
            _lvLib.EndUpdate();
        }

        /// <summary>忽略记录是否命中这个软件：包标识相同，或软件名归一化后相同（联想库与 winget 是同一个软件）。</summary>
        /// <param name="ig">忽略记录。</param>
        /// <param name="id">软件的包标识。</param>
        /// <param name="name">软件的显示名。</param>
        /// <param name="version">目录里的最新版本。</param>
        /// <returns>命中返回 true。</returns>
        private static bool IgnoreHits(IgnoreEntry ig, string id, string name, string version)
        {
            bool sameApp = string.Equals(ig.Id, id, StringComparison.OrdinalIgnoreCase);
            if (!sameApp)
            {
                string key = Utils.Key(name);
                sameApp = key.Length >= 2 && key == Utils.Key(ig.Name);
            }
            if (!sameApp) return false;
            if (ig.Permanent) return true;
            return !string.IsNullOrEmpty(version) && ig.Version == version;
        }

        private string StateText(SoftInfo row, LocalApp local)
        {
            string name = row.DisplayName ?? row.Name;
            if (_cfg.Ignores.Any(i => i.Permanent && IgnoreHits(i, row.Id, name, row.Version))) return "已永久忽略";
            if (_cfg.Ignores.Any(i => !i.Permanent && IgnoreHits(i, row.Id, name, row.Version))) return "本次已忽略";

            if (local == null) return "未安装";
            int cmp = Utils.CompareVer(local.Version, row.Version);
            if (cmp < 0) return "可更新 " + local.Version + " → " + row.Version;
            if (cmp == 0) return "已是最新";
            if (cmp > 0) return "本地更新";
            return "版本无法比对";
        }

        private List<SoftInfo> SelectedRows()
        {
            var rows = new List<SoftInfo>();
            foreach (ListViewItem item in _lvLib.SelectedItems)
            {
                var row = item.Tag as SoftInfo;
                if (row != null) rows.Add(row);
            }
            return rows;
        }

        // ---------- 对比版本 ----------
        private void DoCompare()
        {
            var rows = SelectedRows();
            if (rows.Count == 0)
            {
                MessageBox.Show(this, "先在列表里选中要对比的软件（可多选）。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Cursor = Cursors.WaitCursor;
            var sb = new StringBuilder();
            foreach (var row in rows)
            {
                if (row.Source == "联想库")
                {
                    var ldetail = LenovoStore.Detail(row.Id.Substring("lenovo:".Length));
                    if (ldetail != null)
                    {
                        if (!string.IsNullOrEmpty(ldetail.Version)) row.Version = ldetail.Version;
                        if (!string.IsNullOrEmpty(ldetail.Name)) row.DisplayName = ldetail.Name;
                        row.Url = "";
                    }
                }
                else if (row.Source != "自定义")
                {
                    var detail = Winget.Show(row.Id);
                    if (detail != null)
                    {
                        if (!string.IsNullOrEmpty(detail.DisplayName)) row.DisplayName = detail.DisplayName;
                        if (!string.IsNullOrEmpty(detail.Version)) row.Version = detail.Version;
                        if (!string.IsNullOrEmpty(detail.Url)) row.Url = detail.Url;
                        if (!string.IsNullOrEmpty(detail.Sha256)) row.Sha256 = detail.Sha256;
                    }
                }
                var local = MatchLocal(row);
                sb.AppendLine(row.DisplayName ?? row.Name
                    + "  |  本地：" + (local == null ? "未安装" : (local.Version.Length == 0 ? "未知" : local.Version))
                    + "  |  目录最新：" + row.Version
                    + "  |  " + StateText(row, local));
            }
            Cursor = Cursors.Default;
            FillLib();
            MessageBox.Show(this, sb.ToString(), "版本对比结果", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ---------- 忽略 ----------
        private void DoIgnore(bool permanent)
        {
            var rows = SelectedRows();
            if (rows.Count == 0)
            {
                MessageBox.Show(this, "先选中要忽略的软件。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            foreach (var row in rows)
            {
                string name = row.DisplayName ?? row.Name;
                string key = Utils.Key(name);
                // 同一个软件在联想库和 winget 里各有一条：两条记录一起替换掉，避免「已忽略」里出现重复
                _cfg.Ignores.RemoveAll(i => string.Equals(i.Id, row.Id, StringComparison.OrdinalIgnoreCase)
                    || (key.Length >= 2 && Utils.Key(i.Name) == key));
                _cfg.Ignores.Add(new IgnoreEntry
                {
                    Id = row.Id,
                    Name = name,
                    Version = permanent ? "" : row.Version,
                    Permanent = permanent
                });
            }
            _cfg.Save();
            FillIgnoreList();
            BuildUpdateRows();
            if (!_searching) ShowUpdateList(); else FillLib();
            _lblState.Text = permanent ? "已加入永久忽略，可在「已忽略更新」里恢复" : "已忽略这些软件的当前版本，下次目录更新后才会再提醒";
        }

        private void FillIgnoreList()
        {
            _lvIgnore.BeginUpdate();
            _lvIgnore.Items.Clear();
            var seen = new Dictionary<string, IgnoreEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var ig in _cfg.Ignores)
            {
                string key = Utils.Key(ig.Name);
                if (key.Length == 0) key = "id:" + (ig.Id ?? "");
                if (seen.ContainsKey(key)) continue;
                seen[key] = ig;
                var item = new ListViewItem(ig.Name ?? ig.Id);
                item.SubItems.Add(ig.Permanent ? "全部版本" : ig.Version);
                item.SubItems.Add(ig.Permanent ? "永久忽略" : "本次忽略");
                item.SubItems.Add(ig.Id);
                item.Tag = ig;
                _lvIgnore.Items.Add(item);
            }
            _lvIgnore.EndUpdate();
        }

        private void DoMakePermanent()
        {
            foreach (ListViewItem item in _lvIgnore.SelectedItems)
            {
                var ig = item.Tag as IgnoreEntry;
                if (ig == null) continue;
                ig.Permanent = true;
                ig.Version = "";
            }
            _cfg.Save();
            FillIgnoreList();
            FillLib();
            _lblState.Text = "已转为永久忽略";
        }

        private void DoUnignore()
        {
            var targets = new List<ListViewItem>();
            foreach (ListViewItem item in _lvIgnore.SelectedItems) targets.Add(item);
            foreach (var item in targets)
            {
                var ig = item.Tag as IgnoreEntry;
                if (ig != null) _cfg.Ignores.Remove(ig);
            }
            _cfg.Save();
            FillIgnoreList();
            FillLib();
            _lblState.Text = "已取消忽略，刷新后重新可见";
        }

        // ---------- 自定义下载地址 ----------
        private void DoCustomUrl()
        {
            var rows = SelectedRows();
            SoftInfo row = rows.Count > 0 ? rows[0] : null;
            using (var dlg = new CustomUrlDialog(row))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                var entry = new CustomEntry
                {
                    Id = row != null ? row.Id : ("custom:" + Utils.Norm(dlg.InputName)),
                    Name = dlg.InputName,
                    Version = dlg.InputVersion,
                    Url = dlg.InputUrl,
                    Sha256 = dlg.InputSha
                };
                _cfg.Customs.RemoveAll(c => c.Id == entry.Id);
                _cfg.Customs.Add(entry);
                _cfg.Save();
                _lblState.Text = "已保存自定义下载地址：" + entry.Name;
                DoSearch();
            }
        }

        private void ImportCustoms()
        {
            using (var dlg = new OpenFileDialog { Filter = "JSON 清单|*.json|所有文件|*.*" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var list = new JavaScriptSerializer().Deserialize<List<CustomEntry>>(File.ReadAllText(dlg.FileName, Encoding.UTF8));
                    if (list == null || list.Count == 0) throw new Exception("清单为空或格式不对");
                    foreach (var c in list)
                    {
                        if (string.IsNullOrWhiteSpace(c.Name) || string.IsNullOrWhiteSpace(c.Url)) continue;
                        if (string.IsNullOrWhiteSpace(c.Id)) c.Id = "custom:" + Utils.Norm(c.Name);
                        _cfg.Customs.RemoveAll(x => x.Id == c.Id);
                        _cfg.Customs.Add(c);
                    }
                    _cfg.Save();
                    MessageBox.Show(this, "已导入 " + list.Count + " 条自定义软件。", "导入完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "导入失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        // ---------- 下载 ----------
        private void DoDownload()
        {
            var rows = SelectedRows();
            if (rows.Count == 0)
            {
                MessageBox.Show(this, "先在列表里选中一个软件（也可以直接右键这一行）。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (rows.Count == 1) DownloadRow(rows[0]); else QueueMany(rows);
        }

        private bool _queueingMany;

        /// <summary>对某个软件执行「解析直链 → 丢进下载页」。</summary>
        /// <param name="row">要下载的软件信息。</param>
        private void DownloadRow(SoftInfo row)
        {
            string err = TryQueue(row);
            if (err == null) return;
            MessageBox.Show(this, err + "\n可以给它填「自定义下载地址」，或者换个来源试试。",
                "取不到下载地址", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>列表里选了多个软件时，一次把它们都排进下载页。</summary>
        /// <param name="rows">选中的软件。</param>
        private void QueueMany(List<SoftInfo> rows)
        {
            var failed = new List<string>();
            _queueingMany = true;
            Cursor = Cursors.WaitCursor;
            try
            {
                foreach (var row in rows)
                {
                    string err = TryQueue(row);
                    if (err != null) failed.Add(err);
                    Application.DoEvents();
                }
            }
            finally
            {
                _queueingMany = false;
                Cursor = Cursors.Default;
                FillLib();
            }

            if (failed.Count == 0)
            {
                _lblState.Text = "已把 " + rows.Count + " 个软件排进「下载」页";
                return;
            }
            _lblState.Text = "已排队 " + (rows.Count - failed.Count) + " 个，失败 " + failed.Count + " 个";
            MessageBox.Show(this,
                "成功排队 " + (rows.Count - failed.Count) + " 个，下面这些取不到地址：\n\n"
                + string.Join("\n", failed.Take(12).ToArray())
                + (failed.Count > 12 ? "\n…共 " + failed.Count + " 个" : ""),
                "部分失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>解析一个软件的直链并加入下载任务。</summary>
        /// <param name="row">要下载的软件信息。</param>
        /// <returns>失败原因；成功返回 null。</returns>
        private string TryQueue(SoftInfo row)
        {
            string url = row.Url;
            string sha = row.Sha256;

            var custom = _cfg.Customs.FirstOrDefault(c => c.Id == row.Id);
            if (custom != null && !string.IsNullOrEmpty(custom.Url))
            {
                url = custom.Url;
                sha = custom.Sha256;
            }

            if (string.IsNullOrEmpty(url) && row.Id.StartsWith("lenovo:", StringComparison.OrdinalIgnoreCase))
            {
                _lblState.Text = "正在到联想库取「" + (row.DisplayName ?? row.Name) + "」的直链…";
                if (!_queueingMany) Cursor = Cursors.WaitCursor;
                try
                {
                    url = LenovoStore.DownloadUrl(row.Id.Substring("lenovo:".Length));
                    if (url.Length > 0) row.Url = url;
                }
                catch (Exception ex)
                {
                    Log.Write("取联想库直链失败 " + row.Id + "：" + ex.Message);
                }
                if (!_queueingMany) Cursor = Cursors.Default;
            }

            if (string.IsNullOrEmpty(url) && row.Source != "自定义" && row.Source != "联想库")
            {
                _lblState.Text = "正在解析「" + (row.DisplayName ?? row.Name) + "」的官方直链…";
                if (!_queueingMany) Cursor = Cursors.WaitCursor;
                SoftInfo detail = null;
                try
                {
                    // winget 认不出的 ARP 条目没有可用的包标识，先按名字到目录里找真包
                    if (!row.Id.StartsWith("ARP\\", StringComparison.OrdinalIgnoreCase)
                        && !row.Id.StartsWith("MSIX\\", StringComparison.OrdinalIgnoreCase))
                    {
                        detail = Winget.Show(row.Id);
                    }
                    if (detail == null)
                    {
                        var alt = Winget.FindCatalog(row.DisplayName ?? row.Name);
                        if (alt != null)
                        {
                            row.Id = alt.Id;
                            detail = Winget.Show(alt.Id);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("解析直链失败 " + row.Id + "：" + ex.Message);
                }
                if (!_queueingMany) Cursor = Cursors.Default;
                if (detail == null || string.IsNullOrEmpty(detail.Url))
                    return "「" + (row.DisplayName ?? row.Name) + "」在目录里没有可下载的地址";
                url = detail.Url;
                sha = detail.Sha256;
                row.Url = url;
                row.Sha256 = sha;
                if (!string.IsNullOrEmpty(detail.DisplayName)) row.DisplayName = detail.DisplayName;
                if (!string.IsNullOrEmpty(detail.Version)) row.Version = detail.Version;
                if (!_queueingMany) FillLib();
            }

            if (string.IsNullOrEmpty(url))
                return "「" + (row.DisplayName ?? row.Name) + "」取不到直链";

            SaveSettings();
            string dir = _cfg.DownloadDir;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            string fileName = Path.GetFileName(url.Split('?')[0]);
            if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOf('.') < 0) fileName = Utils.Norm(row.Name) + ".exe";
            foreach (char c in Path.GetInvalidFileNameChars()) fileName = fileName.Replace(c, '_');

            _pendingPath = Path.Combine(dir, fileName);
            _pendingSha = sha;
            _dc.Add(row.DisplayName ?? row.Name, url, _pendingPath, sha);
            RefreshDownloadList();
            _tabs.SelectedIndex = 0;
            _pb.Value = 0;
            _lblSpeed.Text = "";
            _timer.Start();
            _lblState.Text = "已加入下载队列：" + (row.DisplayName ?? row.Name) + "  →  " + _pendingPath;
            return null;
        }

        /// <summary>下载页里选中的任务。</summary>
        /// <returns>选中的任务；没选中返回 null。</returns>
        private DownloadJob SelectedJob()
        {
            if (_lvDl.SelectedItems.Count == 0) return null;
            return _lvDl.SelectedItems[0].Tag as DownloadJob;
        }

        /// <summary>把任务队列画到「下载」页：新任务加行，老任务只更新文字，避免整表重建。</summary>
        private void RefreshDownloadList()
        {
            // 清掉被「清除已完成」删掉的行
            for (int i = _lvDl.Items.Count - 1; i >= 0; i--)
            {
                var job = _lvDl.Items[i].Tag as DownloadJob;
                if (job == null || !_dc.Jobs.Contains(job)) _lvDl.Items.RemoveAt(i);
            }

            foreach (var job in _dc.Jobs)
            {
                ListViewItem item = null;
                foreach (ListViewItem it in _lvDl.Items)
                {
                    if (ReferenceEquals(it.Tag, job)) { item = it; break; }
                }
                if (item == null)
                {
                    item = new ListViewItem(job.Name);
                    item.SubItems.Add("排队");
                    item.SubItems.Add("");
                    item.SubItems.Add("等待开始");
                    item.Tag = job;
                    _lvDl.Items.Add(item);
                }

                if (job.Dl == null) continue;
                var d = job.Dl;

                int pct = d.TotalSize > 0 ? (int)(d.Done * 100 / d.TotalSize) : 0;
                item.SubItems[1].Text = d.TotalSize > 0
                    ? pct + "%   " + Utils.SizeText(d.Done) + " / " + Utils.SizeText(d.TotalSize)
                    : Utils.SizeText(d.Done);

                int now = Environment.TickCount;
                double secs = (now - job.LastTick) / 1000.0;
                if (secs >= 1)
                {
                    long delta = d.Done - job.LastBytes;
                    job.SpeedText = (delta > 0 && !d.Paused && !d.Finished) ? Utils.SizeText((long)(delta / secs)) + "/s" : "";
                    job.LastBytes = d.Done;
                    job.LastTick = now;
                }
                item.SubItems[2].Text = job.SpeedText;

                if (d.Cancelled) item.SubItems[3].Text = "已取消";
                else if (!string.IsNullOrEmpty(d.Error)) item.SubItems[3].Text = "失败：" + d.Error;
                else if (d.Finished) item.SubItems[3].Text = string.IsNullOrEmpty(job.Note) ? "完成" : "完成（" + job.Note + "）";
                else item.SubItems[3].Text = d.Status;
            }
        }

        /// <summary>打开某个任务的安装包；文件还没下完就打开它所在的目录。</summary>
        /// <param name="job">目标任务。</param>
        private void OpenJobFile(DownloadJob job)
        {
            if (job == null) return;
            try
            {
                if (File.Exists(job.OutPath)) Process.Start(job.OutPath);
                else if (Directory.Exists(Path.GetDirectoryName(job.OutPath))) Process.Start(Path.GetDirectoryName(job.OutPath));
            }
            catch (Exception ex)
            {
                Log.Write("打开文件失败：" + ex.Message);
            }
        }

        /// <summary>右键时把光标下那一行选中，否则菜单操作会用到别的行。</summary>
        /// <param name="lv">列表控件。</param>
        /// <param name="e">鼠标事件参数。</param>
        private static void SelectRowUnderCursor(ListView lv, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            var hit = lv.GetItemAt(e.X, e.Y);
            if (hit == null) return;
            if (!hit.Selected)
            {
                lv.SelectedItems.Clear();
                hit.Selected = true;
            }
            hit.Focused = true;
        }

        /// <summary>在「已安装软件」里右键更新：先到目录按名字找包，再走下载流程。</summary>
        private void DoUpdateLocal()
        {
            if (_lvLocal.SelectedItems.Count == 0) return;
            var app = _lvLocal.SelectedItems[0].Tag as LocalApp;
            if (app == null) return;

            Cursor = Cursors.WaitCursor;
            _lblState.Text = "正在到联想库/目录里找「" + app.Name + "」…";
            SoftInfo hit = null;
            try
            {
                hit = MatchLenovoCatalog(app.Name);
                if (hit == null && Winget.Available) hit = Winget.FindCatalog(app.Name);
            }
            catch (Exception ex)
            {
                Log.Write("查找目录失败 " + app.Name + "：" + ex.Message);
            }
            Cursor = Cursors.Default;

            if (hit == null)
            {
                MessageBox.Show(this,
                    "目录里没有「" + app.Name + "」这个包。\n可以去官网更新，或用「自定义下载地址」把直链填进来。",
                    "目录未收录", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _lblState.Text = "目录未收录：" + app.Name;
                return;
            }

            DownloadRow(new SoftInfo { Name = app.Name, DisplayName = app.Name, Id = hit.Id, Version = hit.Version, Source = hit.Source });
        }

        /// <summary>在「已安装软件」里右键：切到软件库并按这个名字搜索。</summary>
        private void SearchForLocal()
        {
            if (_lvLocal.SelectedItems.Count == 0) return;
            var app = _lvLocal.SelectedItems[0].Tag as LocalApp;
            if (app == null) return;
            _tabs.SelectedIndex = 1;
            _txtSearch.Text = app.Name;
            DoSearch();
        }

        private void OnTick()
        {
            _dc.Tick();
            RefreshDownloadList();

            var d = _dc.Latest();
            if (d == null)
            {
                _timer.Stop();
                return;
            }

            DateTime now = DateTime.Now;
            long delta = d.Done - _lastBytes;
            double secs = (now - _lastTick).TotalSeconds;
            string speed = "";
            if (secs >= 1)
            {
                if (delta > 0 && !d.Paused && !d.Finished) speed = Utils.SizeText((long)(delta / secs)) + "/s";
                _lastBytes = d.Done;
                _lastTick = now;
            }

            if (d.TotalSize > 0) _pb.Value = Math.Min(100, (int)(d.Done * 100 / d.TotalSize));
            _lblState.Text = "下载：" + d.Status + "  " + Utils.SizeText(d.Done)
                + (d.TotalSize > 0 ? " / " + Utils.SizeText(d.TotalSize) : "");
            _lblSpeed.Text = speed;

            if (d.Finished)
            {
                _pb.Value = 100;
                _lblState.Text = "下载完成：" + d.OutPath;
            }
            else if (d.Cancelled || !string.IsNullOrEmpty(d.Error))
            {
                _lblState.Text = d.Cancelled ? "下载已取消" : "下载失败：" + d.Error;
            }

            bool anyOpen = false;
            foreach (var job in _dc.Jobs)
            {
                if (!job.Closed) { anyOpen = true; break; }
            }
            if (!anyOpen) _timer.Stop();
        }

        // ---------- 已装软件查更新 ----------
        private void DoCheckUpdates()
        {
            _lblState.Text = "正在刷新版本信息…";
            Cursor = Cursors.WaitCursor;
            try
            {
                if (Winget.Available) _wingetLocalCache = Winget.LocalList();
                _wingetRetried = false;
                _lenovoHits.Clear();
                ApplyWingetLocal();
                StartLenovoScan();
                _lblState.Text = _updateRows.Count > 0
                    ? "检测完成：本机 " + _updateRows.Count + " 个软件可更新，主页已同步"
                    : "检测完成：本机软件都已是最新";
            }
            catch (Exception ex)
            {
                _lblState.Text = "检测失败：" + ex.Message;
                Log.Write("刷新版本失败：" + ex.Message);
            }
            finally
            {
                Cursor = Cursors.Default;
            }
        }
    }

    // ==================== 自定义地址对话框 ====================
    public class CustomUrlDialog : Form
    {
        public string InputName { get; private set; }
        public string InputVersion { get; private set; }
        public string InputUrl { get; private set; }
        public string InputSha { get; private set; }

        public CustomUrlDialog(SoftInfo row)
        {
            Text = "自定义下载地址";
            Width = 640;
            Height = 260;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            Font = new Font("Microsoft YaHei UI", 9F);

            var lblName = new Label { Text = "软件名称", Location = new Point(16, 20), AutoSize = true };
            var txtName = new TextBox { Location = new Point(110, 16), Width = 500, Text = row == null ? "" : (row.DisplayName ?? row.Name) };
            var lblVer = new Label { Text = "版本号", Location = new Point(16, 58), AutoSize = true };
            var txtVer = new TextBox { Location = new Point(110, 54), Width = 200, Text = row == null ? "" : row.Version };
            var lblUrl = new Label { Text = "下载地址", Location = new Point(16, 96), AutoSize = true };
            var txtUrl = new TextBox { Location = new Point(110, 92), Width = 500, Text = row == null ? "" : row.Url };
            var lblSha = new Label { Text = "SHA256", Location = new Point(16, 134), AutoSize = true };
            var txtSha = new TextBox { Location = new Point(110, 130), Width = 500, Text = row == null ? "" : row.Sha256 };

            var lblTip = new Label
            {
                Text = "SHA256 可以留空；填了就校验，不填也能下载。",
                Location = new Point(110, 160),
                AutoSize = true,
                ForeColor = Color.FromArgb(140, 140, 140)
            };

            var btnOk = new Button { Text = "保存", Location = new Point(420, 186), Width = 90, Height = 30, DialogResult = DialogResult.OK, FlatStyle = FlatStyle.System };
            var btnNo = new Button { Text = "取消", Location = new Point(520, 186), Width = 90, Height = 30, DialogResult = DialogResult.Cancel, FlatStyle = FlatStyle.System };

            Controls.AddRange(new Control[] { lblName, txtName, lblVer, txtVer, lblUrl, txtUrl, lblSha, txtSha, lblTip, btnOk, btnNo });
            AcceptButton = btnOk;
            CancelButton = btnNo;

            btnOk.Click += (s, e) =>
            {
                var name = txtName.Text.Trim();
                var url = txtUrl.Text.Trim();
                if (name.Length == 0 || url.Length == 0)
                {
                    MessageBox.Show(this, "软件名称和下载地址都要填。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    DialogResult = DialogResult.None;
                    return;
                }
                InputName = name;
                InputVersion = txtVer.Text.Trim();
                InputUrl = url;
                InputSha = txtSha.Text.Trim().ToLowerInvariant();
            };
        }
    }

    // ==================== 入口 ====================
    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args.Length > 0 && args[0] == "--selftest")
            {
                SelfTest.Run(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "selftest.txt"));
                return;
            }

            if (args.Length > 1 && args[0] == "--probe")
            {
                new MainForm().ProbeGui("微信", args[1]);
                return;
            }

            if (args.Length > 1 && args[0] == "--probe2")
            {
                new MainForm().ProbeDeep(args[1]);
                return;
            }

            if (args.Length > 2 && args[0] == "--probe3")
            {
                new MainForm().ProbeResolve(args[1], args[2]);
                return;
            }

            if (args.Length > 2 && args[0] == "--probe4")
            {
                new MainForm().ProbeLenovo(args[1], args[2]);
                return;
            }

            if (args.Length > 2 && args[0] == "--probe5")
            {
                new MainForm().ProbeDownload(args[1], args[2], 8);
                return;
            }

            if (args.Length > 3 && args[0] == "--probe6")
            {
                new MainForm().ProbeDownload(args[1], args[2], int.Parse(args[3]));
                return;
            }

            if (args.Length > 1 && args[0] == "--probe8")
            {
                new MainForm().ProbeDownloadWindow(args[1]);
                return;
            }

            if (args.Length > 1 && args[0] == "--probe9")
            {
                new MainForm().ProbePage(0, args[1], 45000);
                return;
            }

            if (args.Length > 3 && args[0] == "--probe7")
            {
                new MainForm().ProbePause(args[1], args[2], int.Parse(args[3]));
                return;
            }

            if (args.Length > 2 && args[0] == "--uiprobe")
            {
                new MainForm().ProbePage(int.Parse(args[1]), args[2]);
                return;
            }

            try
            {
                Application.Run(new MainForm());
            }
            catch (Exception ex)
            {
                Log.Write("崩溃：" + ex);
                MessageBox.Show("程序启动失败：" + ex.Message, "八线软件管家", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    // ==================== 自检 ====================
    public static class SelfTest
    {
        public static void Run(string reportPath)
        {
            var sb = new StringBuilder();
            Action<string> w = s => sb.AppendLine(s);

            w("== 自检开始 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ==");
            w("winget 可用：" + Winget.Available);

            var rows = Winget.Search("微信");
            w("搜索「微信」结果数：" + rows.Count);
            foreach (var r in rows.Take(3)) w("  " + r.Name + " | " + r.Id + " | " + r.Version);

            var detail = Winget.Show("Tencent.WeChat");
            if (detail != null)
            {
                w("WeChat 直链：" + detail.Url);
                w("WeChat 显示名：" + detail.DisplayName + "  版本：" + detail.Version + "  哈希：" + detail.Sha256);
            }
            else
            {
                w("WeChat 直链：取不到");
            }

            var local = Inventory.Scan();
            w("本机已装软件数：" + local.Count);
            var wx = local.FirstOrDefault(a => Utils.Norm(a.Name) == Utils.Norm("微信"));
            w("本机微信版本：" + (wx == null ? "未找到" : wx.Version));

            w("版本比较 3.9.12.57 vs 3.9.12 → " + Utils.CompareVer("3.9.12.57", "3.9.12"));
            w("版本比较 1.2.3 vs 1.10.0 → " + Utils.CompareVer("1.2.3", "1.10.0"));
            w("版本比较 空 vs 1.0 → " + Utils.CompareVer("", "1.0"));

            // 下载自检
            string dir = Path.Combine(Path.GetTempPath(), "faststore8_selftest");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string outPath = Path.Combine(dir, "wechat_setup.exe");
            var dl = new Downloader();
            dl.Start("https://dldir1v6.qq.com/weixin/Windows/WeChatSetup.exe", outPath, 8);
            var sw = Stopwatch.StartNew();
            while (!dl.Finished && string.IsNullOrEmpty(dl.Error) && sw.Elapsed.TotalSeconds < 120)
            {
                Thread.Sleep(300);
            }
            if (dl.Finished)
            {
                double secs = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                w("8线程下载：" + Utils.SizeText(dl.Done) + " / " + secs.ToString("N1") + "s = " + Utils.SizeText((long)(dl.Done / secs)) + "/s");
                w("哈希比对：" + (HashOf(outPath) == "c29fc05630cfc95ef6483f6b5b52aabfe74265bb260e210e78ae437d305d8990" ? "一致" : "不一致"));
            }
            else
            {
                w("8线程下载失败：" + dl.Error);
            }

            // 清理自检：造一个 8 天前的记录
            var cfg = new Config();
            var oldFile = Path.Combine(dir, "old_setup.exe");
            File.WriteAllText(oldFile, "x");
            cfg.History.Add(new HistoryEntry { Path = oldFile, Time = DateTime.UtcNow.AddDays(-8).Ticks });
            var freshFile = Path.Combine(dir, "fresh_setup.exe");
            File.WriteAllText(freshFile, "y");
            cfg.History.Add(new HistoryEntry { Path = freshFile, Time = DateTime.UtcNow.Ticks });
            var msg = Cleaner.Sweep(cfg);
            w("清理结果：" + msg);
            w("8天前文件还在：" + File.Exists(oldFile));
            w("当天文件还在：" + File.Exists(freshFile));

            try
            {
                if (File.Exists(outPath)) File.Delete(outPath);
                if (File.Exists(freshFile)) File.Delete(freshFile);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }

            w("== 自检结束 ==");
            File.WriteAllText(reportPath, sb.ToString(), Encoding.UTF8);
        }

        private static string HashOf(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
            {
                var hash = sha.ComputeHash(fs);
                var sb = new StringBuilder();
                foreach (byte b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
