using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoAccept
{
    internal enum HistoryKind { Accepted, Held, Decision, Skipped, Failed, GaveUp }

    /// <summary>One thing AutoAccept did (or deliberately didn't do).</summary>
    internal sealed class HistoryEntry
    {
        public DateTime Time;
        public HistoryKind Kind;
        public string Process = "";
        public string Label = "";
        public string Detail = "";
        public string Text = "";
        public string Window = "";

        public string KindText
        {
            get
            {
                switch (Kind)
                {
                    case HistoryKind.Accepted: return "Accepted";
                    case HistoryKind.Held: return "Held for you";
                    case HistoryKind.Decision: return "Your decision";
                    case HistoryKind.Skipped: return "Skipped";
                    case HistoryKind.Failed: return "Failed";
                    default: return "Gave up";
                }
            }
        }

        /// <summary>The command / prompt text without VS Code's boilerplate, for one-line display.</summary>
        public string ShortText
        {
            get
            {
                string t = Text ?? "";
                int i = t.IndexOf("command?:", StringComparison.OrdinalIgnoreCase);
                if (i >= 0) t = t.Substring(i + 9);
                t = t.Replace(" Inspect this in the accessible view with Alt+F2", "").Trim();
                return t.Length > 0 ? t : (Detail ?? "");
            }
        }
    }

    /// <summary>Rebuilds the history from autoaccept.log, so it survives restarts.</summary>
    internal static class HistoryLog
    {
        // 2026-11-20 19:04:33.898  ACCEPT   [Code] "Allow"  invoke  | text: ...  | window: ...
        static readonly Regex Line = new Regex(
            @"^(?<t>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3})\s+(?<k>[A-Z]+)\s+\[(?<p>[^\]]*)\] ""(?<l>[^""]*)""(?<rest>.*)$",
            RegexOptions.Compiled);

        public const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";

        public static List<HistoryEntry> Load(string logPath, int max)
        {
            var list = new List<HistoryEntry>();
            foreach (string path in new[] { logPath + ".old", logPath })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            HistoryEntry e = Parse(line);
                            if (e != null) list.Add(e);
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (list.Count > max) list.RemoveRange(0, list.Count - max);
            return list;
        }

        public static HistoryEntry Parse(string line)
        {
            Match m = Line.Match(line);
            if (!m.Success) return null;
            HistoryKind kind;
            switch (m.Groups["k"].Value)
            {
                case "ACCEPT": kind = HistoryKind.Accepted; break;
                case "BLOCKED": kind = HistoryKind.Held; break;
                case "DECISION": kind = HistoryKind.Decision; break;
                case "SKIP": kind = HistoryKind.Skipped; break;
                case "FAIL": kind = HistoryKind.Failed; break;
                case "GIVEUP": kind = HistoryKind.GaveUp; break;
                default: return null;
            }
            DateTime t;
            if (!TryParseTime(m.Groups["t"].Value, out t)) return null;

            string rest = m.Groups["rest"].Value, window = "", text = "";
            int wi = rest.LastIndexOf("  | window: ", StringComparison.Ordinal);
            if (wi >= 0) { window = rest.Substring(wi + 12); rest = rest.Substring(0, wi); }
            int ti = rest.IndexOf("  | text: ", StringComparison.Ordinal);
            if (ti >= 0) { text = rest.Substring(ti + 10); rest = rest.Substring(0, ti); }

            var e = new HistoryEntry();
            e.Time = t;
            e.Kind = kind;
            e.Process = m.Groups["p"].Value;
            e.Label = m.Groups["l"].Value;
            e.Detail = rest.Trim();
            e.Text = text.Trim();
            e.Window = window.Trim();
            return e;
        }

        // ------------------------------------------------------------------ keeping the file tidy
        // Callers serialise access to the file (Scanner's logLock).

        /// <summary>Moves the history from where 1.0 kept it (next to the exe) to <paramref name="newPath"/>.
        /// Clean() then hides the secrets in it.</summary>
        public static void Move(string oldPath, string newPath)
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(newPath)); } catch { }
            if (oldPath == null) return;
            foreach (string suffix in new[] { ".old", "" })
            {
                string from = oldPath + suffix, to = newPath + suffix;
                try
                {
                    if (!File.Exists(from)) continue;
                    string moved = File.ReadAllText(from, Encoding.UTF8);
                    string existing = File.Exists(to) ? File.ReadAllText(to, Encoding.UTF8) : "";
                    WriteAtomic(to, moved + existing);   // anything at the old place is older
                    File.Delete(from);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>Rewrites the log: hides secrets (Secrets.Hide), drops entries older than
        /// <paramref name="keepHours"/>, and removes the prompt text when <paramref name="keepText"/> is false.
        /// Writes only when something changed. Returns the time of the oldest entry left (when the next one
        /// expires), DateTime.MaxValue if none is left, or DateTime.MinValue if a file couldn't be read.</summary>
        public static DateTime Clean(string logPath, int keepHours, bool keepText)
        {
            DateTime cutoff = DateTime.Now.AddHours(-keepHours);
            DateTime oldest = DateTime.MaxValue;
            foreach (string path in new[] { logPath + ".old", logPath })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                    var kept = new List<string>(lines.Length);
                    bool changed = false;
                    foreach (string line in lines)
                    {
                        DateTime t;
                        if (line.Length < 23 || !TryParseTime(line.Substring(0, 23), out t) || t < cutoff)
                        {
                            changed = true;
                            continue;
                        }
                        if (t < oldest) oldest = t;
                        string s = Secrets.Hide(line);
                        if (!keepText) s = StripText(s);
                        if (s != line) changed = true;
                        kept.Add(s);
                    }
                    if (!changed) continue;
                    if (kept.Count == 0) File.Delete(path);
                    else WriteAtomic(path, string.Join(Environment.NewLine, kept) + Environment.NewLine);
                }
                catch (IOException) { oldest = DateTime.MinValue; }            // locked: try again soon
                catch (UnauthorizedAccessException) { oldest = DateTime.MinValue; }
            }
            return oldest;
        }

        /// <summary>Deletes the whole history (the log and its .old file).</summary>
        public static void Delete(string logPath)
        {
            foreach (string path in new[] { logPath + ".old", logPath, logPath + ".tmp" })
                try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        static bool TryParseTime(string s, out DateTime t)
        {
            return DateTime.TryParseExact(s, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
        }

        /// <summary>The line without its "  | text: ..." part (the window title stays).</summary>
        static string StripText(string line)
        {
            int ti = line.IndexOf("  | text: ", StringComparison.Ordinal);
            if (ti < 0) return line;
            int wi = line.LastIndexOf("  | window: ", StringComparison.Ordinal);
            return wi > ti ? line.Substring(0, ti) + line.Substring(wi) : line.Substring(0, ti);
        }

        static void WriteAtomic(string path, string text)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
    }
}
