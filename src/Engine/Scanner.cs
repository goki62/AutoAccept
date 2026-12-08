using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace AutoAccept
{
    /// <summary>Snapshot of the scanner state for the UI thread.</summary>
    internal sealed class ScanStatus
    {
        public bool Enabled;
        public int WindowsWatched;
        public string WatchedNames = "";
        public int AcceptedToday;
        public int HeldToday;
        public int PendingCount;         // prompts counting down right now (each has its own countdown)
        public string PendingLabel = ""; // the one that will be pressed first
        public string PendingProcess = "";
        public DateTime PendingStart;
        public DateTime PendingDue;
        public string LastAction;
        public DateTime LastActionAt;
        public string Error;
        public DateTime ErrorAt;
        public int HeldCount;            // risky prompts on screen left for the user
        public string BlockedReason;     // the first of them (null = none)
        public string BlockedProcess = "";
        public int DecisionCount;        // questions / multiple-choice prompts waiting for the user
        public string DecisionText;      // the first of them (null = none)
        public string DecisionProcess = "";
        public IntPtr AttentionHwnd;     // the IDE window to bring up when the user clicks the card
        public int AlertSeq;             // increments for each new held prompt or decision, for the notification
        public bool AlertIsDecision;     // the newest one: a decision (true) or a held risky command (false)
        public string AlertText = "";    // its text / the matched command
        public string AlertProcess = "";
        public IntPtr AlertHwnd;
        public int HistorySeq;           // increments whenever the history changes
        public string NeedsRestore;      // a minimized window whose content can't be seen until it's shown once

        public bool HasPending { get { return PendingCount > 0; } }
    }

    /// <summary>Background loop: scan -> countdown -> re-verify -> click -> log.
    /// Every prompt on screen gets its own countdown, so prompts in several windows or chats are
    /// accepted side by side instead of waiting in line.</summary>
    internal sealed class Scanner
    {
        sealed class Pending
        {
            public Candidate C;
            public string Rid;       // the button the countdown started for
            public DateTime Start;
            public DateTime Due;
        }

        const int MaxAttempts = 2;   // 1 = Invoke, 2 = mouse click (auto mode, only when the IDE is the front window)
        const int MaxHistory = 1000;
        const long MaxLogBytes = 1L * 1024 * 1024;

        readonly object gate = new object();
        readonly object logLock = new object();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly string logPath;
        readonly int ownPid;

        // shared with the UI thread (guarded by gate)
        Config cfg;
        bool enabled, stopRequested, skipRequested, cleanRequested;
        int windowsWatched;
        string watchedNames = "", needsRestore;
        string lastAction, lastError;
        DateTime lastActionAt, lastErrorAt;
        int pendingCount;
        string pendingLabel = "", pendingProcess = "";
        DateTime pendingStart, pendingDue;
        int heldCount, decisionCount;
        string blockedReason, blockedProcess, decisionText, decisionProcess;
        int historySeq, alertSeq;
        bool alertIsDecision;
        string alertText = "", alertProcess = "";
        IntPtr attentionHwnd, alertHwnd;
        readonly List<HistoryEntry> history;
        DateTime countsDay;
        int acceptedToday, heldToday;

        // scanner thread only. A "group" is one prompt: one chat in VS Code (it shows one confirmation at a
        // time), or "this button label in this window" in apps without a recognisable chat (Candidate.GroupKey).
        readonly Dictionary<string, Pending> pendings = new Dictionary<string, Pending>();  // group -> countdown
        readonly HashSet<string> skipped = new HashSet<string>();                         // groups skipped by the user
        readonly Dictionary<string, DateTime> cooldown = new Dictionary<string, DateTime>(); // group / "d:"+decline id -> until
        readonly Dictionary<string, int> attempts = new Dictionary<string, int>();         // runtime id -> clicks so far
        readonly Dictionary<string, string> blocked = new Dictionary<string, string>();    // runtime id -> matched text
        readonly Dictionary<string, string> blockNotified = new Dictionary<string, string>(); // group -> reason already announced
        readonly Dictionary<string, ChatInfo> chatInfo = new Dictionary<string, ChatInfo>(); // runtime id -> which chat
        readonly Dictionary<string, Attention> decisions = new Dictionary<string, Attention>(); // waiting for the user's answer
        readonly HashSet<string> decisionIds = new HashSet<string>();                     // candidate runtime ids that are decisions
        readonly HashSet<string> ignored = new HashSet<string>();                          // runtime ids given up on / stale
        readonly HashSet<IntPtr> staleWindows = new HashSet<IntPtr>();                     // minimized windows that stopped updating
        readonly Dictionary<string, DateTime> riskWaitSince = new Dictionary<string, DateTime>(); // runtime id -> VS Code still assessing since
        readonly Dictionary<IntPtr, int> scanFailures = new Dictionary<IntPtr, int>();     // window -> scans failed in a row
        const int MaxRiskWaitMs = 20000;
        string lastLoggedError;
        DateTime nextCleanAt;   // when the oldest history entry expires

        /// <param name="oldLogPath">Where 1.0 kept the history; it is moved to <paramref name="logPath"/>.</param>
        public Scanner(Config config, string logPath, string oldLogPath)
        {
            cfg = config;
            enabled = config.Enabled;
            this.logPath = logPath;
            ownPid = Process.GetCurrentProcess().Id;
            DateTime oldest;
            lock (logLock)
            {
                HistoryLog.Move(oldLogPath, logPath);
                oldest = HistoryLog.Clean(logPath, config.KeepHistoryHours, config.LogCommandText);
            }
            ScheduleClean(oldest, config.KeepHistoryHours);
            history = HistoryLog.Load(logPath, MaxHistory);
            RecountToday();
            Log("START", null, "watching [" + string.Join(", ", config.Processes) + "], delay " + config.DelayMs + " ms");
        }

        // ---------------------------------------------------------------- UI-facing API

        public bool Enabled { get { lock (gate) return enabled; } }

        public void SetEnabled(bool on)
        {
            lock (gate)
            {
                if (enabled == on) return;
                enabled = on;
                if (!on) pendingCount = 0;   // the scanner drops its countdowns on its next pass
            }
            Log(on ? "RESUME" : "PAUSE", null, "");
            wake.Set();
        }

        public void UpdateConfig(Config c, bool applyEnabled)
        {
            lock (gate)
            {
                if (c.LogCommandText != cfg.LogCommandText || c.KeepHistoryHours != cfg.KeepHistoryHours) cleanRequested = true;
                cfg = c;
                if (applyEnabled) { enabled = c.Enabled; if (!enabled) pendingCount = 0; }
            }
            Log("CONFIG", null, "reloaded: watching [" + string.Join(", ", c.Processes) + "], delay " + c.DelayMs + " ms");
            wake.Set();
        }

        public void RequestSkip() { lock (gate) skipRequested = true; wake.Set(); }

        public void Stop() { lock (gate) stopRequested = true; wake.Set(); }

        public void ReportError(string msg)
        {
            lock (gate) { lastError = msg; lastErrorAt = DateTime.UtcNow; }
            if (msg != lastLoggedError) { lastLoggedError = msg; Log("ERROR", null, msg); }
        }

        public void Note(string msg)
        {
            lock (gate) { lastAction = msg; lastActionAt = DateTime.UtcNow; }
        }

        public ScanStatus Snapshot()
        {
            lock (gate)
            {
                if (DateTime.Today != countsDay) RecountToday();
                var s = new ScanStatus();
                s.Enabled = enabled;
                s.WindowsWatched = windowsWatched;
                s.WatchedNames = watchedNames;
                s.AcceptedToday = acceptedToday;
                s.HeldToday = heldToday;
                s.LastAction = lastAction;
                s.LastActionAt = lastActionAt;
                s.Error = lastError;
                s.ErrorAt = lastErrorAt;
                s.PendingCount = enabled ? pendingCount : 0;
                s.PendingLabel = pendingLabel;
                s.PendingProcess = pendingProcess;
                s.PendingStart = pendingStart;
                s.PendingDue = pendingDue;
                s.HeldCount = heldCount;
                s.BlockedReason = blockedReason;
                s.BlockedProcess = blockedProcess ?? "";
                s.DecisionCount = decisionCount;
                s.DecisionText = decisionText;
                s.DecisionProcess = decisionProcess ?? "";
                s.AttentionHwnd = attentionHwnd;
                s.AlertSeq = alertSeq;
                s.AlertIsDecision = alertIsDecision;
                s.AlertText = alertText ?? "";
                s.AlertProcess = alertProcess ?? "";
                s.AlertHwnd = alertHwnd;
                s.HistorySeq = historySeq;
                s.NeedsRestore = needsRestore;
                return s;
            }
        }

        /// <summary>Oldest first.</summary>
        public List<HistoryEntry> GetHistory()
        {
            lock (gate) return new List<HistoryEntry>(history);
        }

        /// <summary>Deletes the whole history: the log file, its .old file and the entries in memory.</summary>
        public void ClearHistory()
        {
            lock (logLock) HistoryLog.Delete(logPath);
            lock (gate)
            {
                history.Clear();
                historySeq++;
                RecountToday();
            }
        }

        bool LogText { get { lock (gate) return cfg.LogCommandText; } }

        /// <summary>Rewrites the log with the current history settings (scanner thread: the only thread
        /// that adds history entries, so reloading can't lose one).</summary>
        void CleanLog(Config c)
        {
            DateTime oldest;
            lock (logLock) oldest = HistoryLog.Clean(logPath, c.KeepHistoryHours, c.LogCommandText);
            ScheduleClean(oldest, c.KeepHistoryHours);
            List<HistoryEntry> h = HistoryLog.Load(logPath, MaxHistory);
            lock (gate)
            {
                history.Clear();
                history.AddRange(h);
                historySeq++;
                // today's numbers on the card don't drop when this morning's entries expire
                if (DateTime.Today != countsDay) RecountToday();
            }
        }

        /// <summary>The next cleanup runs when the oldest entry left expires, at most once a minute (anything
        /// written later expires later). Sleep or a clock change just makes the next check run at once.</summary>
        void ScheduleClean(DateTime oldest, int keepHours)
        {
            DateTime now = DateTime.Now, soonest = now.AddMinutes(1), due;
            if (oldest == DateTime.MinValue) due = soonest;                                         // file was locked
            else if ((DateTime.MaxValue - oldest).TotalHours <= keepHours) due = now.AddHours(keepHours); // none left
            else due = oldest.AddHours(keepHours);
            nextCleanAt = due < soonest ? soonest : due;
        }

        void RecountToday()   // caller holds gate (or constructor)
        {
            countsDay = DateTime.Today;
            acceptedToday = history.Count(e => e.Kind == HistoryKind.Accepted && e.Time.Date == countsDay);
            heldToday = history.Count(e => e.Kind == HistoryKind.Held && e.Time.Date == countsDay);
        }

        void AddHistory(HistoryKind kind, Candidate c, string detail)
        {
            AddHistory(kind, c.Window, c.Button.Norm, detail, c.Text);
        }

        void AddHistory(HistoryKind kind, TargetWindow w, string label, string detail, string text)
        {
            var e = new HistoryEntry();
            e.Time = DateTime.Now;
            e.Kind = kind;
            e.Process = w.Process;
            e.Label = label ?? "";
            e.Detail = Secrets.Hide(detail ?? "");
            e.Text = LogText ? Secrets.Hide(text ?? "") : "";
            e.Window = w.Title;
            lock (gate)
            {
                history.Add(e);
                if (history.Count > MaxHistory) history.RemoveAt(0);
                historySeq++;
                if (DateTime.Today != countsDay) RecountToday();
                else if (kind == HistoryKind.Accepted) acceptedToday++;
                else if (kind == HistoryKind.Held) heldToday++;
            }
        }

        // ---------------------------------------------------------------- loop

        public void Run()
        {
            while (true)
            {
                Config c;
                bool on, clean;
                lock (gate)
                {
                    if (stopRequested) return;
                    c = cfg;
                    on = enabled;
                    clean = cleanRequested;
                    cleanRequested = false;
                }
                if (clean || DateTime.Now >= nextCleanAt)
                {
                    try { CleanLog(c); }
                    catch (Exception ex)
                    {
                        nextCleanAt = DateTime.Now.AddMinutes(1);
                        ReportError("history cleanup failed: " + ex.Message);
                    }
                }
                int sleep = c.PollMs;
                try { sleep = Tick(c, on); }
                catch (Exception ex) { ReportError("scan failed: " + ex.Message); }
                wake.WaitOne(Math.Max(30, sleep));
            }
        }

        /// <summary>One scan. Returns how long to sleep before the next one.</summary>
        int Tick(Config c, bool on)
        {
            bool skipReq;
            lock (gate) { skipReq = skipRequested; skipRequested = false; }

            if (!on)
            {
                pendings.Clear();
                lock (gate)
                {
                    pendingCount = 0; windowsWatched = 0; watchedNames = ""; needsRestore = null;
                    heldCount = 0; blockedReason = null; decisionCount = 0; decisionText = null;
                    attentionHwnd = IntPtr.Zero;
                }
                return c.PollMs;
            }

            List<TargetWindow> windows = WindowFinder.Find(c, ownPid);
            var sw = Stopwatch.StartNew();
            var found = new List<Candidate>();
            var presentDecisions = new HashSet<string>();
            string restore = null;
            foreach (TargetWindow w in windows)
            {
                WindowScan scan;
                try { scan = Uia.ScanWindow(w.Hwnd); }
                catch (ElementNotAvailableException) { continue; }
                catch (ArgumentException) { continue; }          // window closed mid-scan
                catch (Exception ex)
                {
                    // One failed scan is usually the IDE re-drawing mid-query; only a repeat is worth a red dot.
                    int n;
                    scanFailures.TryGetValue(w.Hwnd, out n);
                    scanFailures[w.Hwnd] = ++n;
                    if (n >= 2) ReportError(w.Process + ": " + ex.Message);
                    continue;
                }
                scanFailures.Remove(w.Hwnd);
                List<ButtonInfo> buttons = scan.Buttons;

                // Copilot is asking a question (its options are never clicked): tell the user.
                foreach (QuestionInfo q in scan.Questions)
                {
                    string key = "q:" + w.Hwnd.ToInt64().ToString("X") + "|" + q.Id;
                    presentDecisions.Add(key);
                    NoteDecision(w, key, q.Text);
                }

                // Chromium stops updating a window's accessibility tree once it is minimized (and a window
                // minimized before it was ever shown exposes only its title-bar buttons), so new prompts there
                // can't be seen. Say so right away; behind other windows works fine.
                if (w.Minimized)
                    restore = w.Process + " is minimized: new prompts there can't be seen. Keep it behind other windows instead";
                else staleWindows.Remove(w.Hwnd);

                foreach (ButtonInfo b in buttons)
                {
                    string label;
                    int pri = Rules.MatchAccept(b.Norm, c, out label);
                    if (pri < 0) continue;
                    if (Rules.DeniedBy(b.Norm, c) != null) continue;
                    ButtonInfo decline = Rules.FindDeclineNearby(b, buttons, c);
                    if (c.RequireDeclineNearby && decline == null) continue;
                    // VS Code: only Copilot's permission prompts. Buttons outside the chat are none of our
                    // business, and buttons inside a question card are the user's decision.
                    ChatInfo chat = Chat(b);
                    if (c.IsChatOnly(w.Process) && chat.Area != ChatArea.Chat) continue;
                    var cand = new Candidate();
                    cand.Button = b;
                    cand.Decline = decline;
                    cand.Window = w;
                    cand.Label = label;
                    cand.Priority = pri;
                    cand.Chat = chat;
                    found.Add(cand);
                }
            }
            sw.Stop();
            if (chatInfo.Count > 2000) chatInfo.Clear();

            DateTime now = DateTime.UtcNow;
            var presentGroups = new HashSet<string>(found.Select(f => f.GroupKey));
            var presentIds = new HashSet<string>(found.Select(f => f.Button.RuntimeId));
            decisionIds.RemoveWhere(k => !presentIds.Contains(k));
            foreach (Candidate f in found)
                if (decisionIds.Contains(f.Button.RuntimeId)) presentDecisions.Add("c:" + f.Button.RuntimeId);
            foreach (string k in decisions.Keys.Where(k => !presentDecisions.Contains(k)).ToList()) decisions.Remove(k);
            skipped.RemoveWhere(k => !presentGroups.Contains(k));   // a skip lasts until that prompt goes away
            foreach (string k in blockNotified.Keys.Where(k => !presentGroups.Contains(k)).ToList()) blockNotified.Remove(k);
            foreach (string k in attempts.Keys.Where(k => !presentIds.Contains(k)).ToList()) attempts.Remove(k);
            foreach (string k in blocked.Keys.Where(k => !presentIds.Contains(k)).ToList()) blocked.Remove(k);
            ignored.RemoveWhere(k => !presentIds.Contains(k));
            foreach (string k in riskWaitSince.Keys.Where(k => !presentIds.Contains(k)).ToList()) riskWaitSince.Remove(k);
            staleWindows.RemoveWhere(h => !windows.Any(w => w.Hwnd == h));
            foreach (IntPtr h in scanFailures.Keys.Where(h => !windows.Any(w => w.Hwnd == h)).ToList()) scanFailures.Remove(h);
            foreach (string k in cooldown.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) cooldown.Remove(k);

            // The user skipped: every prompt counting down right now is left alone until it goes away.
            if (skipReq && pendings.Count > 0)
            {
                foreach (Pending p in pendings.Values)
                {
                    skipped.Add(p.C.GroupKey);
                    Log("SKIP", p.C, "skipped by you" + TextNote(p.C));
                    AddHistory(HistoryKind.Skipped, p.C, "skipped by you");
                }
                Note(pendings.Count == 1 ? "Skipped " + pendings.Values.First().C.Describe()
                                         : "Skipped " + pendings.Count + " prompts");
                pendings.Clear();
            }

            // Follow the countdowns already running.
            foreach (string key in pendings.Keys.ToList())
            {
                Pending p = pendings[key];
                Candidate same = found.Where(f => f.GroupKey == key).OrderBy(f => f.Priority).FirstOrDefault();
                if (same == null)
                {
                    Log("GONE", p.C, "prompt closed before the countdown finished" + TextNote(p.C));
                    pendings.Remove(key);
                    continue;
                }
                if (same.Button.RuntimeId == p.Rid)
                {
                    same.Text = p.C.Text;          // keep what was read when the countdown started
                    p.C = same;                    // fresh element reference for the click
                    continue;
                }
                // A different button: the app re-drew the prompt, or this chat moved on to its next one.
                // Read it again; a new prompt gets a full countdown of its own.
                bool isDecision;
                string reason = CommandGuard.Inspect(same, c, out isDecision);
                if (isDecision) { pendings.Remove(key); DecideByUser(same, presentDecisions); continue; }
                if (reason != null) { pendings.Remove(key); Block(same, reason); continue; }
                if (WaitForRisk(same, c, now)) { pendings.Remove(key); continue; }   // restarts once VS Code has assessed it
                if (same.Text != p.C.Text)
                {
                    Log("GONE", p.C, "prompt changed before the countdown finished" + TextNote(p.C));
                    p.Start = now;
                    p.Due = now.AddMilliseconds(c.DelayMs);
                    Log("PENDING", same, "clicking in " + c.DelayMs + " ms" + TextNote(same));
                }
                p.C = same;
                p.Rid = same.Button.RuntimeId;
            }

            // Start a countdown for every new prompt.
            var busyDeclines = new HashSet<string>(pendings.Values.Where(p => p.C.Decline != null)
                                                              .Select(p => p.C.Decline.RuntimeId));
            var ordered = found
                .Where(f => !skipped.Contains(f.GroupKey) && !cooldown.ContainsKey(f.GroupKey) && !ignored.Contains(f.Button.RuntimeId))
                .OrderBy(f => f.Priority)
                .ThenBy(f => f.Button.Bounds.Y)
                .ToList();
            foreach (Candidate next in ordered)
            {
                string rid = next.Button.RuntimeId;
                if (pendings.ContainsKey(next.GroupKey)) continue;                        // one countdown per prompt
                if (next.Decline != null &&
                    (busyDeclines.Contains(next.Decline.RuntimeId) ||                    // "Allow Once" on a card already counting down
                     cooldown.ContainsKey("d:" + next.Decline.RuntimeId))) continue;      // ... or just pressed
                if (blocked.ContainsKey(rid) || decisionIds.Contains(rid)) continue;   // already left for the user
                if (next.Window.Minimized && attempts.ContainsKey(rid))
                {
                    MarkStale(next);   // a button we already pressed is still "there": the minimized window froze
                    continue;
                }
                bool isDecision;
                string reason = CommandGuard.Inspect(next, c, out isDecision);
                if (isDecision) { DecideByUser(next, presentDecisions); continue; }
                if (reason != null) { Block(next, reason); continue; }
                if (WaitForRisk(next, c, now)) continue;   // looked at again next scan
                var np = new Pending();
                np.C = next;
                np.Rid = rid;
                np.Start = now;
                np.Due = now.AddMilliseconds(c.DelayMs);
                pendings[next.GroupKey] = np;
                if (next.Decline != null) busyDeclines.Add(next.Decline.RuntimeId);
                Log("PENDING", next, "clicking in " + c.DelayMs + " ms (scan took " + sw.ElapsedMilliseconds + " ms)" + TextNote(next));
            }

            // Press every prompt whose countdown is over (each is re-checked right before the click).
            bool fired = false;
            foreach (KeyValuePair<string, Pending> kv in pendings.Where(kv => kv.Value.Due <= now).OrderBy(kv => kv.Value.Due).ToList())
            {
                lock (gate) if (!enabled) break;   // paused meanwhile
                pendings.Remove(kv.Key);
                int result = Fire(kv.Value.C, c);
                if (result == FirePressed) fired = true;
                else if (result == FireDeferred)
                {
                    kv.Value.Due = now.AddMilliseconds(Math.Min(c.PollMs, 300));   // VS Code is assessing it again
                    pendings[kv.Key] = kv.Value;
                }
            }

            // What the card shows.
            Pending first = pendings.Values.OrderBy(p => p.Due).FirstOrDefault();
            List<Candidate> heldNow = found.Where(f => blocked.ContainsKey(f.Button.RuntimeId))
                                           .GroupBy(f => f.GroupKey).Select(g => g.First()).ToList();
            Attention decisionNow = decisions.Values.FirstOrDefault();

            lock (gate)
            {
                pendingCount = pendings.Count;
                if (first != null)
                {
                    pendingLabel = first.C.Button.Norm;
                    pendingProcess = first.C.Window.Process;
                    pendingStart = first.Start;
                    pendingDue = first.Due;
                }
                windowsWatched = windows.Count;
                watchedNames = string.Join(", ", windows.Select(w => w.Process).Distinct(StringComparer.OrdinalIgnoreCase));
                // Behind other windows is fine (and normal): say so, so it doesn't look like it lost the IDE.
                if (windows.Count > 0 && !windows.Any(w => Native.IsForeground(w.Hwnd))) watchedNames += " · in the background";
                needsRestore = restore;
                heldCount = heldNow.Count;
                blockedReason = heldNow.Count == 0 ? null : blocked[heldNow[0].Button.RuntimeId];
                blockedProcess = heldNow.Count == 0 ? null : heldNow[0].Window.Process;
                decisionCount = decisions.Count;
                decisionText = decisionNow == null ? null : decisionNow.Text;
                decisionProcess = decisionNow == null ? null : decisionNow.Window.Process;
                attentionHwnd = decisionNow != null ? decisionNow.Window.Hwnd
                              : (heldNow.Count > 0 ? heldNow[0].Window.Hwnd : IntPtr.Zero);
            }

            if (fired) return Math.Min(c.PollMs, 250);   // look again soon: did the prompts close?
            if (first == null) return c.PollMs;
            int untilDue = (int)Math.Ceiling((first.Due - DateTime.UtcNow).TotalMilliseconds);
            return Math.Max(30, Math.Min(c.PollMs, untilDue));
        }

        /// <summary>Chromium stops updating a window's accessibility tree when it goes from visible to
        /// minimized, so an already-pressed button can linger. Never press it again; ask for a restore.</summary>
        void MarkStale(Candidate cand)
        {
            ignored.Add(cand.Button.RuntimeId);
            if (staleWindows.Add(cand.Window.Hwnd))
                Log("STALE", cand, "window is minimized and its content stopped updating; restore it so new prompts are seen");
        }

        ChatInfo Chat(ButtonInfo b)
        {
            ChatInfo info;
            if (chatInfo.TryGetValue(b.RuntimeId, out info)) return info;
            try { info = Uia.GetChatInfo(b.Element); }
            catch (ElementNotAvailableException) { return new ChatInfo(); }
            catch (InvalidOperationException) { return new ChatInfo(); }
            chatInfo[b.RuntimeId] = info;
            return info;
        }

        /// <summary>A prompt that offers choices: never click it, ask the user.</summary>
        void DecideByUser(Candidate cand, HashSet<string> presentDecisions)
        {
            decisionIds.Add(cand.Button.RuntimeId);
            string key = "c:" + cand.Button.RuntimeId;
            presentDecisions.Add(key);
            string text = cand.Text.Length > 160 ? cand.Text.Substring(0, 159) + "…" : cand.Text;
            NoteDecision(cand.Window, key, text.Length > 0 ? text : "a prompt with " + cand.ChoiceCount + " choices");
        }

        /// <summary>Something waits for the user's answer. Logged, added to history and notified once.</summary>
        void NoteDecision(TargetWindow w, string key, string text)
        {
            if (decisions.ContainsKey(key)) return;
            var a = new Attention();
            a.Window = w;
            a.Text = text;
            decisions[key] = a;
            Announce(true, text, w);
            LogLine("DECISION", w.Process, "question", "needs your decision" + TextPart(text), w.Title);
            AddHistory(HistoryKind.Decision, w, "", "needs your decision", text);
        }

        /// <summary>Leave this prompt to the user: no click, widget shows "Needs you", one notification.</summary>
        void Block(Candidate cand, string reason)
        {
            blocked[cand.Button.RuntimeId] = reason;
            string known;
            if (blockNotified.TryGetValue(cand.GroupKey, out known) && known == reason) return;   // same prompt re-drawn
            blockNotified[cand.GroupKey] = reason;
            Announce(false, reason, cand.Window);
            Log("BLOCKED", cand, "matched \"" + reason + "\", left for you" + TextNote(cand));
            AddHistory(HistoryKind.Held, cand, "matched “" + reason + "”, left for you");
        }

        /// <summary>Tells the widget to notify the user about this one (sound, balloon, taskbar flash).</summary>
        void Announce(bool isDecision, string text, TargetWindow w)
        {
            lock (gate)
            {
                alertSeq++;
                alertIsDecision = isDecision;
                alertText = Secrets.Hide(text);   // notifications end up in Windows' notification history
                alertProcess = w.Process;
                alertHwnd = w.Hwnd;
            }
        }

        string TextNote(Candidate cand) { return TextPart(cand.Text); }

        /// <summary>"  | text: ..." for the log, with secrets hidden; empty when logCommandText is off.</summary>
        string TextPart(string text)
        {
            if (string.IsNullOrEmpty(text) || !LogText) return "";
            string t = Secrets.Hide(text);   // before shortening, so a secret isn't cut in half and missed
            if (t.Length > 2000) t = t.Substring(0, 1999) + "…";
            return "  | text: " + t;
        }

        const int FireLeft = 0, FirePressed = 1, FireDeferred = 2;

        /// <summary>Presses the prompt. FireLeft: left to the user; FireDeferred: VS Code is assessing its
        /// risk again, try again shortly; FirePressed: pressed (or given up on).</summary>
        int Fire(Candidate cand, Config c)
        {
            // Re-read the prompt right before clicking: the command or risk summary may have changed.
            bool isDecision;
            string reason = CommandGuard.Inspect(cand, c, out isDecision);
            if (isDecision) { DecideByUser(cand, new HashSet<string>()); return FireLeft; }
            if (reason != null)
            {
                Block(cand, reason);
                return FireLeft;
            }
            if (WaitForRisk(cand, c, DateTime.UtcNow)) return FireDeferred;

            int n;
            attempts.TryGetValue(cand.Button.RuntimeId, out n);
            n++;
            attempts[cand.Button.RuntimeId] = n;

            if (n > 1 && cand.Window.Minimized) { MarkStale(cand); return FirePressed; }

            if (n > MaxAttempts)
            {
                ignored.Add(cand.Button.RuntimeId);
                Log("GIVEUP", cand, "button still there after " + MaxAttempts + " clicks, leaving it alone" + TextNote(cand));
                AddHistory(HistoryKind.GaveUp, cand, "button still there after " + MaxAttempts + " clicks");
                ReportError("Button didn't respond: " + cand.Describe());
                return FirePressed;
            }

            // Last try: a real mouse click, but only when the IDE is the front window. Otherwise it would hit
            // whatever covers the button (it refuses) or would need the IDE brought forward: Invoke again.
            bool forceMouse = c.ClickMode == "auto" && n == MaxAttempts && Native.IsForeground(cand.Window.Hwnd)
                              && !Native.IsIconic(cand.Window.Hwnd);
            string how, err;
            bool ok;
            FocusGuard.Snapshot before = FocusGuard.Take(cand.Window.Hwnd);
            try { ok = Clicker.Click(cand, c.ClickMode, forceMouse, out how, out err); }
            catch (Exception ex) { ok = false; how = ""; err = ex.Message; }
            TargetWindow tw = cand.Window;
            FocusGuard.Watch(before, msg => LogLine("FOCUS", tw.Process, cand.Button.Norm, msg, tw.Title));

            // Give the app a moment to close the prompt before this prompt (or another button on the
            // same card) is considered again. Other chats and windows are not affected.
            DateTime until = DateTime.UtcNow.AddMilliseconds(c.CooldownMs);
            cooldown[cand.GroupKey] = until;
            if (cand.Decline != null) cooldown["d:" + cand.Decline.RuntimeId] = until;

            if (ok)
            {
                string detail = how + (n > 1 ? " (attempt " + n + ")" : "");
                Log("ACCEPT", cand, detail + TextNote(cand));
                AddHistory(HistoryKind.Accepted, cand, detail);
                Note("Accepted " + cand.Describe());
            }
            else
            {
                Log("FAIL", cand, err + TextNote(cand));
                AddHistory(HistoryKind.Failed, cand, err);
                ReportError("Couldn't click " + cand.Describe() + ": " + err);
            }
            return FirePressed;
        }

        /// <summary>True while VS Code is still assessing the prompt's risk and the command filter is on:
        /// the filter should read VS Code's verdict too. Gives up waiting after MaxRiskWaitMs.</summary>
        bool WaitForRisk(Candidate cand, Config c, DateTime now)
        {
            if (!cand.RiskPending || !c.CommandFilter) return false;
            DateTime since;
            if (!riskWaitSince.TryGetValue(cand.Button.RuntimeId, out since))
            {
                riskWaitSince[cand.Button.RuntimeId] = now;
                Log("WAIT", cand, "VS Code is still assessing the risk; the countdown starts once it's done");
                return true;
            }
            return (now - since).TotalMilliseconds < MaxRiskWaitMs;
        }

        // ---------------------------------------------------------------- log

        void Log(string kind, Candidate c, string detail)
        {
            if (c == null) LogLine(kind, null, null, detail, null);
            else LogLine(kind, c.Window.Process, c.Button.Norm, detail, c.Window.Title);
        }

        /// <summary>One line in history.log: time, kind, [app] "button", detail, | window: title.</summary>
        void LogLine(string kind, string process, string label, string detail, string windowTitle)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append(DateTime.Now.ToString(HistoryLog.TimeFormat, CultureInfo.InvariantCulture))
                  .Append("  ").Append(kind.PadRight(7));
                if (process != null) sb.Append("  [").Append(process).Append("] \"").Append((label ?? "").Replace("\"", "'")).Append('"');
                if (!string.IsNullOrEmpty(detail)) sb.Append("  ").Append(Secrets.Hide(detail.Replace("\r", " ").Replace("\n", " ")));
                if (windowTitle != null) sb.Append("  | window: ").Append(Secrets.Hide(windowTitle));
                sb.Append(Environment.NewLine);

                lock (logLock)
                {
                    var fi = new FileInfo(logPath);
                    if (fi.Exists && fi.Length > MaxLogBytes)
                    {
                        string old = logPath + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(logPath, old);
                    }
                    File.AppendAllText(logPath, sb.ToString(), new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }
}
