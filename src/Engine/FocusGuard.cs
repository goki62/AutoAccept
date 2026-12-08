using System;
using System.Threading;

namespace AutoAccept
{
    /// <summary>
    /// Keeps a press from pulling the IDE in front of what you're doing. Chromium treats a UI Automation
    /// click as a user action, so when the IDE then focuses something (e.g. the chat input) it may restore
    /// itself and come to the front. Before each press we note which window you're in and whether the IDE
    /// was minimized or behind; for a short while afterwards, if the IDE came forward, it is put back
    /// (minimized again, or tucked under your window) and your window gets the focus back.
    /// </summary>
    internal static class FocusGuard
    {
        // The jump comes within ~50 ms of the click (Chromium treats the UI Automation click as a user action and
        // activates its window), so look very often at first.
        const int WatchMs = 2500, FastPollMs = 10, FastForMs = 800, PollMs = 40, MaxReverts = 2;
        static int cancelStamp;   // bumped when you open the IDE yourself (card / notification click)

        internal sealed class Snapshot
        {
            public IntPtr Target, User;   // the IDE window, and your window (the foreground one) at the press
            public bool TargetWasFront, WasIconic, WasAbove;
            public int Stamp;
        }

        /// <summary>Call right before pressing a button in <paramref name="target"/>.</summary>
        public static Snapshot Take(IntPtr target)
        {
            var s = new Snapshot();
            s.Target = target;
            s.User = Root(Native.GetForegroundWindow());
            s.TargetWasFront = s.User == IntPtr.Zero || s.User == target;
            s.WasIconic = Native.IsIconic(target);
            s.WasAbove = !s.TargetWasFront && Above(target, s.User);
            s.Stamp = Thread.VolatileRead(ref cancelStamp);
            return s;
        }

        /// <summary>You asked for the IDE (clicked the card or a notification): stop guarding.</summary>
        public static void Cancel() { Interlocked.Increment(ref cancelStamp); }

        /// <summary>Watches in the background after the press. <paramref name="log"/> gets one line per put-back.</summary>
        public static void Watch(Snapshot s, Action<string> log)
        {
            if (s == null || s.TargetWasFront || IsShell(s.User)) return;   // you were in the IDE (or on the desktop)
            var t = new Thread(() => Run(s, log));
            t.IsBackground = true;
            t.Name = "FocusGuard";
            t.Start();
        }

        static void Run(Snapshot s, Action<string> log)
        {
            try
            {
                int reverts = 0;
                DateTime start = DateTime.UtcNow, end = start.AddMilliseconds(WatchMs);
                while (DateTime.UtcNow < end && reverts < MaxReverts)
                {
                    Thread.Sleep((DateTime.UtcNow - start).TotalMilliseconds < FastForMs ? FastPollMs : PollMs);
                    if (Thread.VolatileRead(ref cancelStamp) != s.Stamp) return;
                    if (!Native.IsWindow(s.Target) || !Native.IsWindow(s.User)) return;
                    IntPtr fg = Root(Native.GetForegroundWindow());
                    if (Native.MouseButtonDown() && ClickingTarget(s.Target))
                    {
                        // You're clicking the IDE or its taskbar button: bringing it up is your doing.
                        if (log != null && (fg == s.Target || (s.WasIconic && !Native.IsIconic(s.Target))))
                            log("came forward while you were clicking it or the taskbar; left in front");
                        return;
                    }
                    bool restored = s.WasIconic && !Native.IsIconic(s.Target);
                    // The focus went to the IDE: its window, or another window of the same app (a minimized
                    // Chromium window can take the focus through an untitled helper window and stay minimized).
                    bool ideFocused = fg != IntPtr.Zero && fg != s.User && (fg == s.Target || SameProcess(fg, s.Target));
                    bool elsewhere = fg != IntPtr.Zero && fg != s.User && !ideFocused;   // you switched to another app
                    bool raised = !s.WasIconic && !s.WasAbove && !elsewhere && Above(s.Target, s.User);
                    if (!restored && !ideFocused && !raised) continue;

                    if (restored)   // minimized again; SW_MINIMIZE also hands the focus to the next window
                        Native.ShowWindow(s.Target, fg == s.Target ? Native.SW_MINIMIZE : Native.SW_SHOWMINNOACTIVE);
                    else if (!s.WasIconic && !elsewhere)   // just under your window (under everything if yours is always-on-top)
                        Native.SetWindowPos(s.Target, Native.IsTopmost(s.User) ? Native.HWND_BOTTOM : s.User, 0, 0, 0, 0,
                            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                    if (!elsewhere && Root(Native.GetForegroundWindow()) != s.User) GiveFocus(s.User);
                    reverts++;
                    if (log != null)
                        log((restored ? "un-minimized" : fg == s.Target ? "came to the front" : ideFocused ? "took the focus" : "moved over your window") +
                            " after the click; put back " + (s.WasIconic ? "(minimized)" : "(behind your window)") +
                            (elsewhere ? "" : ", focus back on \"" + Native.WindowTitle(s.User) + "\""));
                    if (elsewhere) return;
                }
            }
            catch { }   // best effort: never take the app down over this
        }

        /// <summary>SetForegroundWindow from a background app only works while attached to the foreground thread.</summary>
        static void GiveFocus(IntPtr w)
        {
            uint pid;
            uint fgThread = Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
            uint me = Native.GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != me && Native.AttachThreadInput(me, fgThread, true);
            try { Native.SetForegroundWindow(w); }
            finally { if (attached) Native.AttachThreadInput(me, fgThread, false); }
        }

        /// <summary>The top-level owner: a menu or dialog of an app counts as that app's window.</summary>
        static IntPtr Root(IntPtr h)
        {
            if (h == IntPtr.Zero) return IntPtr.Zero;
            IntPtr r = Native.GetAncestor(h, Native.GA_ROOTOWNER);
            return r == IntPtr.Zero ? h : r;
        }

        /// <summary>True if <paramref name="a"/> is above <paramref name="b"/> in the z-order.</summary>
        static bool Above(IntPtr a, IntPtr b)
        {
            for (IntPtr h = Native.GetWindow(a, Native.GW_HWNDPREV); h != IntPtr.Zero; h = Native.GetWindow(h, Native.GW_HWNDPREV))
                if (h == b) return false;
            return true;
        }

        static bool SameProcess(IntPtr a, IntPtr b)
        {
            uint pa, pb;
            Native.GetWindowThreadProcessId(a, out pa);
            Native.GetWindowThreadProcessId(b, out pb);
            return pa != 0 && pa == pb;
        }

        /// <summary>The mouse is over the IDE window or the taskbar (a click there opens the IDE on purpose).
        /// Clicks anywhere else, like in a game or the browser, don't stop the guard.</summary>
        static bool ClickingTarget(IntPtr target)
        {
            Native.POINT p;
            if (!Native.GetCursorPos(out p)) return false;
            IntPtr under = Root(Native.WindowFromPoint(p));
            return under == target || IsShell(under);
        }

        static bool IsShell(IntPtr h)
        {
            string cls = Native.ClassName(h);
            return cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd";
        }
    }
}
