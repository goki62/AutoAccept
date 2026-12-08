using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using SWRect = System.Windows.Rect;

namespace AutoAccept
{
    /// <summary>Decides whether a prompt may be accepted automatically.</summary>
    internal static class CommandGuard
    {
        /// <summary>Reads the prompt into <c>c.Text</c>. Returns null if it may be accepted, otherwise why not.
        /// <paramref name="isDecision"/> is true when the prompt offers choices (radio buttons, checkboxes,
        /// several option buttons): that's the user's decision, never ours.</summary>
        public static string Inspect(Candidate c, Config cfg, out bool isDecision)
        {
            isDecision = false;
            c.Text = PromptText.Read(c, cfg);
            if (c.ChoiceCount >= 2) { isDecision = true; return "it offers " + c.ChoiceCount + " choices"; }
            // VS Code: "Assisted permissions didn't review this request because your organization requires
            // you to approve it." Left to the user unless acceptOrgRequired is on.
            if (!cfg.AcceptOrgRequired && c.Text.IndexOf(OrgRequired, StringComparison.OrdinalIgnoreCase) >= 0)
                return "your organization requires your approval";
            if (!cfg.CommandFilter) return null;
            if (c.Text.Length == 0) return cfg.BlockWhenNoText ? "unreadable prompt" : null;
            return Check(c.Text, cfg);   // null with RiskPending set: the caller waits for VS Code's risk check
        }

        const string OrgRequired = "your organization requires you to approve";

        /// <summary>The text matched by the first commandDenyPatterns entry that hits, or null.</summary>
        public static string Check(string text, Config cfg)
        {
            foreach (string p in cfg.CommandDenyPatterns)
            {
                try
                {
                    Match m = Regex.Match(text, p, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
                    if (!m.Success) continue;
                    string v = m.Value.Trim();
                    if (v.Length == 0) return p;
                    return v.Length > 40 ? v.Substring(0, 39) + "…" : v;
                }
                catch (ArgumentException) { }
                catch (RegexMatchTimeoutException) { }
            }
            return null;
        }
    }

    /// <summary>Reads the text of the prompt a button belongs to (title, message, command).</summary>
    internal static class PromptText
    {
        // VS Code renders the command in a code editor that UIA can't read, but the chat row that owns
        // the prompt is labelled "Chat confirmation required: Run `pwsh` command?: <full command> ...".
        const string ChatMarker = "confirmation required";

        public static string Read(Candidate c, Config cfg)
        {
            var parts = new List<string>();
            c.ChoiceCount = 0;
            c.ChoiceNames.Clear();
            c.RiskPending = false;
            try { ReadCard(c, cfg, parts); }
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
            try { ReadChatRows(c, parts); }
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
            return Regex.Replace(string.Join(" • ", parts), @"\s+", " ").Trim();
        }

        /// <summary>Text of the prompt "card": the smallest container holding both the button and its
        /// decline button. If that only holds buttons, look up to two levels higher.</summary>
        static void ReadCard(Candidate c, Config cfg, List<string> parts)
        {
            TreeWalker walker = TreeWalker.RawViewWalker;
            Native.RECT wr;
            Native.GetWindowRect(c.Window.Hwnd, out wr);
            double winArea = (double)(wr.Right - wr.Left) * (wr.Bottom - wr.Top);
            bool bigWindow = wr.Right - wr.Left > 700 || wr.Bottom - wr.Top > 500;
            bool vsCard = InVsCodeConfirmation(c.Button.Element);

            AutomationElement anc = walker.GetParent(c.Button.Element);
            if (c.Decline != null && c.Decline.HasBounds)
            {
                var target = new System.Windows.Point(c.Decline.CenterX, c.Decline.CenterY);
                for (int i = 0; anc != null && i < 12; i++)
                {
                    SWRect r = anc.Current.BoundingRectangle;
                    if (!r.IsEmpty && r.Contains(target)) break;
                    if (IsTop(anc, c.Window.Hwnd)) break;
                    anc = walker.GetParent(anc);
                }
            }

            for (int extra = 0; anc != null && extra <= 2; extra++)
            {
                SWRect r = anc.Current.BoundingRectangle;
                if (bigWindow && !r.IsEmpty && r.Width * r.Height > 0.5 * winArea) return; // that's the IDE, not a prompt
                int before = parts.Count;
                c.ChoiceCount = CollectText(anc, c, cfg, parts, vsCard);
                if (parts.Count > before || IsTop(anc, c.Window.Hwnd)) return;
                anc = walker.GetParent(anc);
            }
        }

        static bool IsTop(AutomationElement e, IntPtr hwnd)
        {
            return Automation.Compare(e, AutomationElement.RootElement) ||
                   new IntPtr(e.Current.NativeWindowHandle) == hwnd;
        }

        /// <summary>Adds the names and values of everything in the subtree (except buttons and their contents)
        /// to <paramref name="parts"/>. Returns how many choices the prompt offers: radio buttons, checkboxes,
        /// drop-downs, list options, and buttons other than accept / decline / "More Actions" / "details".
        /// On a VS Code confirmation card (<paramref name="vsCard"/>) only buttons in the Allow / Skip row
        /// count: the file chips, diff and expand buttons in the message and the title-bar toolbar are not
        /// answers, and its lists are lists of changed files.</summary>
        static int CollectText(AutomationElement anc, Candidate c, Config cfg, List<string> parts, bool vsCard)
        {
            var req = new CacheRequest();
            req.Add(AutomationElement.NameProperty);
            req.Add(AutomationElement.ControlTypeProperty);
            req.Add(AutomationElement.BoundingRectangleProperty);
            req.Add(AutomationElement.ClassNameProperty);
            req.Add(ValuePattern.ValueProperty);
            AutomationElementCollection all;
            using (req.Activate()) all = anc.FindAll(TreeScope.Subtree, Condition.TrueCondition);

            var buttonRects = new List<SWRect>();
            int choices = 0;
            c.ChoiceNames.Clear();
            foreach (AutomationElement e in all)
            {
                var ct = e.GetCachedPropertyValue(AutomationElement.ControlTypeProperty) as ControlType;
                object r = e.GetCachedPropertyValue(AutomationElement.BoundingRectangleProperty);
                string name = e.GetCachedPropertyValue(AutomationElement.NameProperty) as string ?? "";
                string cls = e.GetCachedPropertyValue(AutomationElement.ClassNameProperty) as string ?? "";
                if (IsRiskLoading(cls, name)) c.RiskPending = true;
                bool isButton = ct == ControlType.Button || ct == ControlType.SplitButton;
                if (isButton && r is SWRect) buttonRects.Add((SWRect)r);
                bool choice;
                if (ct == ControlType.RadioButton || ct == ControlType.CheckBox || ct == ControlType.ComboBox) choice = true;
                else if (ct == ControlType.ListItem) choice = !vsCard;
                else if (isButton && IsOptionButton(Rules.Normalize(name), c, cfg))
                    choice = !vsCard || (r is SWRect && SameRow((SWRect)r, c.Button.Bounds));
                else choice = false;
                if (!choice) continue;
                choices++;
                c.ChoiceNames.Add((ct != null ? ct.ProgrammaticName.Replace("ControlType.", "") : "?") + " “" + name + "”");
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (AutomationElement e in all)
            {
                var ct = e.GetCachedPropertyValue(AutomationElement.ControlTypeProperty) as ControlType;
                if (ct == ControlType.Button || ct == ControlType.SplitButton) continue;
                object r = e.GetCachedPropertyValue(AutomationElement.BoundingRectangleProperty);
                if (r is SWRect && InsideAny((SWRect)r, buttonRects)) continue;   // label text inside a button
                Add(e.GetCachedPropertyValue(AutomationElement.NameProperty) as string, parts, seen);
                Add(e.GetCachedPropertyValue(ValuePattern.ValueProperty) as string, parts, seen);
            }
            return choices;
        }

        /// <summary>A button that is an answer option, not part of a normal Allow / Skip prompt.</summary>
        static bool IsOptionButton(string norm, Candidate c, Config cfg)
        {
            if (norm.Length < 2 || norm == c.Button.Norm) return false;
            if (c.Decline != null && norm == c.Decline.Norm) return false;
            if (Rules.IsDecline(norm, cfg)) return false;
            if (norm.StartsWith("More Actions", StringComparison.OrdinalIgnoreCase)) return false;   // the Allow drop-down
            if (norm.IndexOf("detail", StringComparison.OrdinalIgnoreCase) >= 0) return false;      // "Risk assessment details"
            string label;
            if (Rules.MatchAccept(norm, cfg, out label) >= 0) return false;                          // "Allow Once" next to "Allow"
            return true;
        }

        /// <summary>The button sits in a VS Code chat confirmation card ("chat-confirmation-widget",
        /// "chat-confirmation-widget2" in 1.14x). Copilot's questions use a different card (question carousel).</summary>
        static bool InVsCodeConfirmation(AutomationElement el)
        {
            try
            {
                TreeWalker walker = TreeWalker.RawViewWalker;
                AutomationElement e = walker.GetParent(el);
                for (int i = 0; e != null && i < 14; i++)
                {
                    string cls = e.Current.ClassName ?? "";
                    if (cls.IndexOf("chat-confirmation-widget", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    if (cls.IndexOf("interactive-session", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                    e = walker.GetParent(e);
                }
            }
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
            return false;
        }

        /// <summary>Same row as the accept button: vertical centres closer than ~0.6 button heights.</summary>
        static bool SameRow(SWRect r, SWRect accept)
        {
            if (r.IsEmpty || accept.IsEmpty) return true;   // can't tell: count it, as before
            double h = Math.Max(accept.Height, 12);
            return Math.Abs((r.Y + r.Height / 2) - (accept.Y + accept.Height / 2)) <= 0.6 * h;
        }

        /// <summary>VS Code's risk badge while it is still working: &lt;span class="tool-risk-badge loading"&gt;
        /// with the text "Assessing risk…". The verdict replaces it after a moment.</summary>
        static bool IsRiskLoading(string cls, string name)
        {
            if (cls.IndexOf("tool-risk-badge", StringComparison.OrdinalIgnoreCase) >= 0 &&
                cls.IndexOf("loading", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return name.StartsWith("Assessing risk", StringComparison.OrdinalIgnoreCase);
        }

        static bool InsideAny(SWRect r, List<SWRect> rects)
        {
            if (r.IsEmpty) return false;
            var center = new System.Windows.Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            foreach (SWRect b in rects)
                if (b.Contains(center) && r.Width <= b.Width && r.Height <= b.Height) return true;
            return false;
        }

        static void Add(string s, List<string> parts, HashSet<string> seen)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            s = s.Trim();
            if (s.StartsWith("The editor is not accessible", StringComparison.OrdinalIgnoreCase)) return;
            // VS Code labels the whole card "Chat Confirmation Dialog <title> <message>"
            const string CardLabel = "Chat Confirmation Dialog ";
            if (s.StartsWith(CardLabel, StringComparison.OrdinalIgnoreCase)) s = s.Substring(CardLabel.Length).Trim();
            if (s.Length == 0) return;
            if (seen.Add(s)) parts.Add(s);
        }

        /// <summary>Only the rows of the chat the button belongs to: with two chats open side by side, the
        /// other chat's pending command must not decide this prompt.</summary>
        static void ReadChatRows(Candidate c, List<string> parts)
        {
            AutomationElement root = c.Chat != null && c.Chat.Root != null
                ? c.Chat.Root : AutomationElement.FromHandle(c.Window.Hwnd);
            var req = new CacheRequest();
            req.Add(AutomationElement.NameProperty);
            AutomationElementCollection rows;
            using (req.Activate())
                rows = root.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
            foreach (AutomationElement row in rows)
            {
                string n = row.GetCachedPropertyValue(AutomationElement.NameProperty) as string;
                if (string.IsNullOrEmpty(n)) continue;
                int i = n.IndexOf(ChatMarker, StringComparison.OrdinalIgnoreCase);
                if (i >= 0) parts.Add(n.Substring(i));   // only the pending part, not earlier commands
            }
        }
    }
}
