// Auto Typer - a simple hotkey text expander / auto typer for Windows 10/11
// Single-file C# WinForms app (C# 5 compatible, builds with the csc.exe that ships with Windows).
// Build: run build.bat  (or see README.txt)

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Xml.Serialization;
using System.Net;
using System.Diagnostics;
using System.Reflection;
using System.Web.Script.Serialization;
using Microsoft.Win32;

// The version number lives in the VERSION file. build.bat turns it into Version.g.cs.

namespace AutoTyper
{
    // ------------------------------------------------------------------ data

    public class Entry
    {
        public int Key;        // System.Windows.Forms.Keys virtual-key code (0 = no hotkey)
        public uint Mods;      // HK.ALT | HK.CTRL | HK.SHIFT | HK.WIN
        public string Text = "";
    }

    /// A group of hotkeys that is only active while the Chrome/Edge tab title contains one of its keywords.
    public class HotkeySet
    {
        public string Name = "";
        public string Match = "";        // comma separated keywords, e.g. "facebook, messenger"
        public List<Entry> Items = new List<Entry>();

        public List<string> Keywords()
        {
            List<string> r = new List<string>();
            foreach (string p in (Match ?? "").Split(','))
            {
                string k = NormalizeKeyword(p);
                if (k.Length > 0 && !r.Contains(k)) r.Add(k);
            }
            return r;
        }

        /// "https://www.facebook.com/messages" -> "facebook", "instagram.com" -> "instagram", "Facebook" -> "facebook".
        /// Tab titles contain the site's name, not its address, so web addresses are turned into names.
        public static string NormalizeKeyword(string raw)
        {
            string k = (raw ?? "").Trim().ToLowerInvariant();
            int scheme = k.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0) k = k.Substring(scheme + 3);
            if (k.StartsWith("www.")) k = k.Substring(4);
            if (k.IndexOf(' ') < 0 && k.IndexOf('.') > 0)
            {
                int slash = k.IndexOf('/');
                if (slash >= 0) k = k.Substring(0, slash);
                string[] parts = k.Split(new char[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    // facebook.com -> facebook, m.facebook.com -> facebook, something.com.ph -> something
                    int i = parts.Length - 2;
                    if (parts.Length >= 3 && parts[i].Length <= 3 && (parts[i] == "com" || parts[i] == "co" || parts[i] == "net" || parts[i] == "org")) i--;
                    k = parts[i];
                }
            }
            return k.Trim().TrimEnd('/');
        }

        public bool Matches(string title)
        {
            if (string.IsNullOrEmpty(title)) return false;
            string t = title.ToLowerInvariant();
            foreach (string k in Keywords()) if (t.Contains(k)) return true;
            return false;
        }
    }

    public class AppData
    {
        public List<HotkeySet> Sets = new List<HotkeySet>();
        public List<Entry> Items;        // old (v1) single list, migrated into a set on load
        public int DelayMs = 5;          // delay between characters
        public bool UsePaste = true;     // paste the whole text at once (instant) instead of typing letter by letter
        public int SettingsVersion = 0;  // bumped when a default changes, so old saved settings get the new default
        public bool TopMost = false;
        public bool MinimizeToTray = true;
        public bool AutoCheckUpdates = true;
    }

    // ------------------------------------------------------------------ native

    static class Native
    {
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int RegisterWindowMessage(string name);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool AllowSetForegroundWindow(int processId);

        public static readonly IntPtr HWND_BROADCAST = new IntPtr(0xffff);
        public static readonly int WM_SHOWME = SafeRegister("AutoTyper_ShowMainWindow_7f3c");

        static int SafeRegister(string n) { try { return RegisterWindowMessage(n); } catch { return 0; } }

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        public static extern int GetWindowTextLength(IntPtr hWnd);

        public const int WM_HOTKEY = 0x0312;
        public const uint INPUT_KEYBOARD = 1;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const uint KEYEVENTF_UNICODE = 0x0004;

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL, wParamH;
        }

        public static bool IsDown(int vk)
        {
            return (GetAsyncKeyState(vk) & 0x8000) != 0;
        }
    }

    // ------------------------------------------------------------------ hotkey helpers

    static class HK
    {
        public const uint ALT = 1, CTRL = 2, SHIFT = 4, WIN = 8, NOREPEAT = 0x4000;

        public static string ModsText(uint mods)
        {
            StringBuilder sb = new StringBuilder();
            if ((mods & CTRL) != 0) sb.Append("Ctrl + ");
            if ((mods & ALT) != 0) sb.Append("Alt + ");
            if ((mods & SHIFT) != 0) sb.Append("Shift + ");
            if ((mods & WIN) != 0) sb.Append("Win + ");
            return sb.ToString();
        }

        public static string Describe(int key, uint mods)
        {
            if (key == 0) return "None";
            return ModsText(mods) + KeyName((Keys)key);
        }

        public static string KeyName(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return ((char)('0' + (k - Keys.D0))).ToString();
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return "Num " + (k - Keys.NumPad0);
            switch (k)
            {
                case Keys.Oemtilde: return "`";
                case Keys.OemMinus: return "-";
                case Keys.Oemplus: return "=";
                case Keys.OemOpenBrackets: return "[";
                case Keys.Oem6: return "]";
                case Keys.Oem5: return "\\";
                case Keys.Oem1: return ";";
                case Keys.Oem7: return "'";
                case Keys.Oemcomma: return ",";
                case Keys.OemPeriod: return ".";
                case Keys.OemQuestion: return "/";
                case Keys.Multiply: return "Num *";
                case Keys.Add: return "Num +";
                case Keys.Subtract: return "Num -";
                case Keys.Divide: return "Num /";
                case Keys.Decimal: return "Num .";
                case Keys.Next: return "PageDown";
                case Keys.Prior: return "PageUp";
                case Keys.Return: return "Enter";
                case Keys.Capital: return "CapsLock";
                case Keys.Space: return "Space";
            }
            return k.ToString();
        }

        public static bool IsPlainTypingKey(int key, uint mods)
        {
            if (mods != 0 || key == 0) return false;
            Keys k = (Keys)key;
            bool fKey = k >= Keys.F1 && k <= Keys.F24;
            bool special = k == Keys.Pause || k == Keys.Scroll || k == Keys.Insert;
            return !(fKey || special);
        }
    }

    // ------------------------------------------------------------------ activity log (Help > Activity Log)

    static class Log
    {
        static readonly List<string> lines = new List<string>();
        static readonly object gate = new object();
        public static int Version;

        public static void Add(string msg)
        {
            lock (gate)
            {
                lines.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + msg);
                if (lines.Count > 400) lines.RemoveRange(0, lines.Count - 400);
                Version++;
            }
        }

        public static string Text()
        {
            lock (gate) return string.Join("\r\n", lines.ToArray());
        }
    }

    public class LogForm : Form
    {
        readonly TextBox box;
        int shown = -1;

        public LogForm()
        {
            Text = "Auto Typer - Activity Log";
            Font = Ui.Font;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(Ui.S(640), Ui.S(380));
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;

            Label top = new Label();
            top.Dock = DockStyle.Top;
            top.Height = Ui.S(40);
            top.Padding = new Padding(Ui.S(6), Ui.S(4), Ui.S(6), 0);
            top.Text = "Keep this open, click into the website and press your hotkey. Then click Copy and send the log to whoever is helping you.";

            box = new TextBox();
            box.Multiline = true; box.ReadOnly = true; box.ScrollBars = ScrollBars.Both; box.WordWrap = false;
            box.Dock = DockStyle.Fill;
            box.BackColor = SystemColors.Window;
            box.Font = new Font("Consolas", 9F);

            Panel bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = Ui.S(44);
            Button copy = new Button();
            copy.Text = "Copy"; copy.Size = new Size(Ui.S(90), Ui.S(30)); copy.Location = new Point(Ui.S(8), Ui.S(7));
            copy.Click += delegate { try { Clipboard.SetText(Log.Text().Length > 0 ? Log.Text() : "(empty)"); copy.Text = "Copied!"; } catch { } };
            Button close = new Button();
            close.Text = "Close"; close.Size = new Size(Ui.S(90), Ui.S(30)); close.Location = new Point(Ui.S(106), Ui.S(7));
            close.Click += delegate { Close(); };
            bottom.Controls.Add(copy); bottom.Controls.Add(close);

            Controls.Add(box); Controls.Add(bottom); Controls.Add(top);

            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = 500;
            t.Tick += delegate
            {
                if (shown == Log.Version) return;
                shown = Log.Version;
                box.Text = Log.Text();
                box.SelectionStart = box.TextLength;
                box.ScrollToCaret();
            };
            t.Start();
            FormClosed += delegate { t.Stop(); t.Dispose(); };
        }
    }

    // ------------------------------------------------------------------ typing engine

    static class Typer
    {
        static Native.INPUT Key(ushort vk, ushort scan, uint flags)
        {
            Native.INPUT i = new Native.INPUT();
            i.type = Native.INPUT_KEYBOARD;
            i.U.ki.wVk = vk;
            i.U.ki.wScan = scan;
            i.U.ki.dwFlags = flags;
            return i;
        }

        static int sentOk, sentTotal, lastError;

        static void Send(List<Native.INPUT> inputs)
        {
            if (inputs.Count == 0) return;
            uint n = Native.SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(Native.INPUT)));
            if (n != inputs.Count) lastError = Marshal.GetLastWin32Error();
            sentOk += (int)n;
            sentTotal += inputs.Count;
            inputs.Clear();
        }

        static void ResetStats() { sentOk = 0; sentTotal = 0; lastError = 0; }

        static string Stats()
        {
            string r = "Windows accepted " + sentOk + " of " + sentTotal + " key events";
            if (sentOk < sentTotal)
            {
                r += " (error " + lastError + ")";
                if (lastError == 5) r += ". Access denied: the window may be running as Administrator, or another program is blocking typing";
            }
            return r;
        }

        static void AddChar(List<Native.INPUT> list, char c)
        {
            if (c == '\n') { list.Add(Key(0x0D, 0, 0)); list.Add(Key(0x0D, 0, Native.KEYEVENTF_KEYUP)); return; }
            if (c == '\t') { list.Add(Key(0x09, 0, 0)); list.Add(Key(0x09, 0, Native.KEYEVENTF_KEYUP)); return; }
            list.Add(Key(0, c, Native.KEYEVENTF_UNICODE));
            list.Add(Key(0, c, Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP));
        }

        /// Wait until the user has let go of the hotkey (and its modifiers) so they don't mix into the typed text.
        public static void WaitForKeysUp(int hotkeyVk)
        {
            int[] keys = { 0x10, 0x11, 0x12, 0x5B, 0x5C, hotkeyVk };
            DateTime until = DateTime.Now.AddSeconds(3);
            while (DateTime.Now < until)
            {
                bool any = false;
                foreach (int k in keys) if (k != 0 && Native.IsDown(k)) { any = true; break; }
                if (!any) break;
                Thread.Sleep(15);
            }
            Thread.Sleep(40);
        }

        public static string Type(string text, int delayMs)
        {
            ResetStats();
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            List<Native.INPUT> buf = new List<Native.INPUT>();
            foreach (char c in text)
            {
                AddChar(buf, c);
                if (delayMs > 0) { Send(buf); Thread.Sleep(delayMs); }
                // delay 0 ("Instant"): everything goes out in one batch below
            }
            Send(buf);
            return Stats();
        }

        public static string Paste(string text)
        {
            ResetStats();
            string previous = null;
            try { if (Clipboard.ContainsText()) previous = Clipboard.GetText(); } catch { }
            SetClipboard(text);
            Thread.Sleep(30);
            List<Native.INPUT> l = new List<Native.INPUT>();
            l.Add(Key(0x11, 0, 0));                       // Ctrl down
            l.Add(Key(0x56, 0, 0));                       // V down
            l.Add(Key(0x56, 0, Native.KEYEVENTF_KEYUP));
            l.Add(Key(0x11, 0, Native.KEYEVENTF_KEYUP));
            Send(l);
            Thread.Sleep(400);                            // give the target app time to read the clipboard
            if (previous != null) SetClipboard(previous);
            return Stats();
        }

        public static void SetClipboard(string text)
        {
            for (int i = 0; i < 10; i++)
            {
                try { Clipboard.SetText(text); return; }
                catch (ExternalException) { Thread.Sleep(50); }
            }
        }
    }

    // ------------------------------------------------------------------ updates (GitHub Releases)

    public class UpdateInfo
    {
        public Version Version;
        public string Tag = "", Notes = "", DownloadUrl = "", PageUrl = "";
    }

    static class Updater
    {
        public const string Repo = "geoffreymamcer/auto-typer";

        static Version Norm(Version v)
        {
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
        }

        public static Version Current
        {
            get { return Norm(Assembly.GetExecutingAssembly().GetName().Version); }
        }

        public static string Short(Version v)
        {
            return v.Revision > 0 ? v.ToString(4) : v.ToString(3);
        }

        static void EnableTls()
        {
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }   // TLS 1.2
        }

        /// Returns the newest published release, or null if there are no releases yet. Throws on network errors.
        public static UpdateInfo GetLatest()
        {
            EnableTls();
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + Repo + "/releases/latest");
            req.UserAgent = "AutoTyper-Updater";
            req.Accept = "application/vnd.github+json";
            req.Timeout = 15000;
            string json;
            try
            {
                using (WebResponse resp = req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    json = sr.ReadToEnd();
            }
            catch (WebException ex)
            {
                HttpWebResponse r = ex.Response as HttpWebResponse;
                if (r != null && r.StatusCode == HttpStatusCode.NotFound) return null;
                throw;
            }
            return Parse(json);
        }

        public static UpdateInfo Parse(string json)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            Dictionary<string, object> d = (Dictionary<string, object>)js.DeserializeObject(json);
            UpdateInfo u = new UpdateInfo();
            u.Tag = Str(d, "tag_name");
            u.Notes = Str(d, "body");
            u.PageUrl = Str(d, "html_url");
            Version v;
            if (!Version.TryParse(u.Tag.TrimStart('v', 'V'), out v)) return null;
            u.Version = Norm(v);
            object assets;
            if (d.TryGetValue("assets", out assets) && assets is object[])
            {
                foreach (object o in (object[])assets)
                {
                    Dictionary<string, object> a = o as Dictionary<string, object>;
                    if (a == null) continue;
                    if (Str(a, "name").EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        u.DownloadUrl = Str(a, "browser_download_url");
                        break;
                    }
                }
            }
            return u;
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            object o;
            return d.TryGetValue(key, out o) && o != null ? o.ToString() : "";
        }

        public static WebClient Client()
        {
            EnableTls();
            WebClient wc = new WebClient();
            wc.Headers[HttpRequestHeader.UserAgent] = "AutoTyper-Updater";
            return wc;
        }
    }

    // ------------------------------------------------------------------ UI helpers

    static class Ui
    {
        public static float Scale = 1f;
        public static int S(int v) { return (int)Math.Round(v * Scale); }
        public static Font Font = new Font("Segoe UI", 9F);

        static Bitmap Canvas(out Graphics g)
        {
            int size = S(16);
            Bitmap b = new Bitmap(size, size);
            g = Graphics.FromImage(b);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            return b;
        }

        public static Bitmap Check()
        {
            Graphics g; Bitmap b = Canvas(out g); float s = b.Width;
            using (Pen p = new Pen(Color.FromArgb(34, 160, 60), s / 5.5f))
            {
                p.StartCap = p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                g.DrawLines(p, new PointF[] { new PointF(s * .15f, s * .55f), new PointF(s * .42f, s * .80f), new PointF(s * .88f, s * .22f) });
            }
            g.Dispose(); return b;
        }

        public static Bitmap Cross()
        {
            Graphics g; Bitmap b = Canvas(out g); float s = b.Width;
            using (Pen p = new Pen(Color.FromArgb(220, 40, 40), s / 5.5f))
            {
                p.StartCap = p.EndCap = LineCap.Round;
                g.DrawLine(p, s * .2f, s * .2f, s * .8f, s * .8f);
                g.DrawLine(p, s * .8f, s * .2f, s * .2f, s * .8f);
            }
            g.Dispose(); return b;
        }

        public static Bitmap Pencil()
        {
            Graphics g; Bitmap b = Canvas(out g); float s = b.Width;
            using (Pen p = new Pen(Color.FromArgb(230, 150, 30), s / 4.5f))
                g.DrawLine(p, s * .78f, s * .22f, s * .32f, s * .68f);
            using (Brush br = new SolidBrush(Color.FromArgb(70, 70, 70)))
                g.FillPolygon(br, new PointF[] { new PointF(s * .18f, s * .84f), new PointF(s * .24f, s * .58f), new PointF(s * .42f, s * .76f) });
            g.Dispose(); return b;
        }

        public static Bitmap PauseIcon(bool paused)
        {
            Graphics g; Bitmap b = Canvas(out g); float s = b.Width;
            if (paused)
            {
                using (Brush br = new SolidBrush(Color.FromArgb(34, 160, 60)))
                    g.FillPolygon(br, new PointF[] { new PointF(s * .25f, s * .15f), new PointF(s * .85f, s * .5f), new PointF(s * .25f, s * .85f) });
            }
            else
            {
                using (Brush br = new SolidBrush(Color.FromArgb(60, 110, 200)))
                {
                    g.FillRectangle(br, s * .22f, s * .15f, s * .2f, s * .7f);
                    g.FillRectangle(br, s * .58f, s * .15f, s * .2f, s * .7f);
                }
            }
            g.Dispose(); return b;
        }

        public static Bitmap UpdateIcon()
        {
            Graphics g; Bitmap b = Canvas(out g); float s = b.Width;
            Color c = Color.FromArgb(40, 120, 220);
            using (Pen p = new Pen(c, s / 7f))
                g.DrawArc(p, s * .18f, s * .18f, s * .64f, s * .64f, 300, 290);
            using (Brush br = new SolidBrush(c))
                g.FillPolygon(br, new PointF[] { new PointF(s * .62f, s * .02f), new PointF(s * .98f, s * .26f), new PointF(s * .58f, s * .42f) });
            g.Dispose(); return b;
        }

        public static Button MakeButton(string text, Image img, int x, int y)
        {
            Button b = new Button();
            b.Text = text;
            b.Image = img;
            b.ImageAlign = ContentAlignment.MiddleLeft;
            b.TextImageRelation = TextImageRelation.ImageBeforeText;
            b.Location = new Point(S(x), S(y));
            b.Size = new Size(S(84), S(32));
            b.Padding = new Padding(S(6), 0, S(4), 0);
            return b;
        }
    }

    // ------------------------------------------------------------------ hotkey capture box

    public class HotkeyBox : TextBox
    {
        public int Key;
        public uint Mods;

        public HotkeyBox()
        {
            ReadOnly = true;
            BackColor = SystemColors.Window;
            ShortcutsEnabled = false;
            Text = "None";
        }

        public void SetHotkey(int key, uint mods)
        {
            Key = key; Mods = mods;
            Text = HK.Describe(key, mods);
            SelectionStart = Text.Length;
        }

        static uint ModsFrom(Keys keyData)
        {
            uint m = 0;
            if ((keyData & Keys.Control) != 0) m |= HK.CTRL;
            if ((keyData & Keys.Alt) != 0) m |= HK.ALT;
            if ((keyData & Keys.Shift) != 0) m |= HK.SHIFT;
            try
            {
                if ((Native.GetKeyState(0x5B) & 0x8000) != 0 || (Native.GetKeyState(0x5C) & 0x8000) != 0) m |= HK.WIN;
            }
            catch { }
            return m;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys code = keyData & Keys.KeyCode;
            uint mods = ModsFrom(keyData);

            if (code == Keys.ShiftKey || code == Keys.ControlKey || code == Keys.Menu || code == Keys.LWin || code == Keys.RWin)
            {
                string partial = HK.ModsText(mods);
                Text = partial.Length > 0 ? partial : HK.Describe(Key, Mods);
                return true;
            }
            if (mods == 0 && (code == Keys.Back || code == Keys.Delete)) { SetHotkey(0, 0); return true; }
            if (mods == 0 && (code == Keys.Escape || code == Keys.Tab)) return base.ProcessCmdKey(ref msg, keyData);

            SetHotkey((int)code, mods);
            return true;
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            if (Control.ModifierKeys == Keys.None) Text = HK.Describe(Key, Mods);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            SelectionStart = Text.Length;
            SelectionLength = 0;
        }

        protected override void OnLeave(EventArgs e)
        {
            base.OnLeave(e);
            Text = HK.Describe(Key, Mods);
        }
    }

    // ------------------------------------------------------------------ "Set Hotkey And Text" dialog

    public class EditDialog : Form
    {
        public HotkeyBox Hotkey;
        public TextBox Body;
        readonly Func<int, uint, bool> isTaken;
        readonly bool isNew;

        public EditDialog(Entry e, Func<int, uint, bool> isTaken)
        {
            this.isTaken = isTaken;
            isNew = e == null;
            Text = "Set Hotkey And Text";
            Font = Ui.Font;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            ClientSize = new Size(Ui.S(470), Ui.S(370));
            MinimumSize = new Size(Ui.S(380), Ui.S(280));

            GroupBox grp = new GroupBox();
            grp.Location = new Point(Ui.S(8), Ui.S(2));
            grp.Size = new Size(ClientSize.Width - Ui.S(16), ClientSize.Height - Ui.S(54));
            grp.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            Label l1 = new Label();
            l1.Text = "Hotkey:"; l1.AutoSize = true; l1.Location = new Point(Ui.S(6), Ui.S(17));

            Hotkey = new HotkeyBox();
            Hotkey.Location = new Point(Ui.S(54), Ui.S(14));
            Hotkey.Width = grp.Width - Ui.S(62);
            Hotkey.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label l2 = new Label();
            l2.Text = "Text:"; l2.AutoSize = true; l2.Location = new Point(Ui.S(20), Ui.S(46));

            Body = new TextBox();
            Body.Multiline = true;
            Body.AcceptsReturn = true;
            Body.AcceptsTab = true;
            Body.ScrollBars = ScrollBars.Both;
            Body.WordWrap = false;
            Body.Location = new Point(Ui.S(54), Ui.S(44));
            Body.Size = new Size(grp.Width - Ui.S(62), grp.Height - Ui.S(54));
            Body.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Body.MaxLength = 0;

            grp.Controls.Add(l1); grp.Controls.Add(Hotkey); grp.Controls.Add(l2); grp.Controls.Add(Body);

            Button ok = Ui.MakeButton("Ok", Ui.Check(), 0, 0);
            ok.Size = new Size(Ui.S(110), Ui.S(34));
            ok.Location = new Point(ClientSize.Width / 2 - Ui.S(130), ClientSize.Height - Ui.S(44));
            ok.Anchor = AnchorStyles.Bottom;
            ok.Click += OnOk;

            Button cancel = Ui.MakeButton("Cancel", Ui.Cross(), 0, 0);
            cancel.Size = new Size(Ui.S(110), Ui.S(34));
            cancel.Location = new Point(ClientSize.Width / 2 + Ui.S(20), ClientSize.Height - Ui.S(44));
            cancel.Anchor = AnchorStyles.Bottom;
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;

            Controls.Add(grp); Controls.Add(ok); Controls.Add(cancel);

            if (e != null)
            {
                Hotkey.SetHotkey(e.Key, e.Mods);
                Body.Text = (e.Text ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
            }

            Shown += delegate
            {
                if (isNew) Hotkey.Focus();
                else { Body.Focus(); Body.SelectionStart = 0; Body.SelectionLength = 0; }
            };
        }

        void OnOk(object sender, EventArgs e)
        {
            if (Body.Text.Length == 0)
            {
                MessageBox.Show(this, "Please enter the text to type.", "Auto Typer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Body.Focus();
                return;
            }
            if (Hotkey.Key != 0 && isTaken(Hotkey.Key, Hotkey.Mods))
            {
                MessageBox.Show(this, "\"" + HK.Describe(Hotkey.Key, Hotkey.Mods) + "\" is already used by another item.\nPlease pick a different hotkey.",
                    "Auto Typer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Hotkey.Focus();
                return;
            }
            if (HK.IsPlainTypingKey(Hotkey.Key, Hotkey.Mods))
            {
                DialogResult r = MessageBox.Show(this,
                    "You picked a single key (\"" + HK.Describe(Hotkey.Key, Hotkey.Mods) + "\") with no Ctrl/Alt/Shift.\n\n" +
                    "On the websites this set is for, that key will type this text instead of typing normally.\n" +
                    "(On every other site it works like a normal key.)\n\n" +
                    "Use it anyway?", "Auto Typer", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) { Hotkey.Focus(); return; }
            }
            DialogResult = DialogResult.OK;
        }
    }

    // ------------------------------------------------------------------ "Website Set" dialog

    public class SetDialog : Form
    {
        public TextBox NameBox, MatchBox;
        readonly Func<string, bool> nameTaken;

        public SetDialog(HotkeySet s, string lastTabTitle, Func<string, bool> nameTaken)
        {
            this.nameTaken = nameTaken;
            Text = s == null ? "New Website Set" : "Edit Website Set";
            Font = Ui.Font;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
            ClientSize = new Size(Ui.S(430), Ui.S(250));

            Label l1 = new Label();
            l1.Text = "Set name:"; l1.AutoSize = true; l1.Location = new Point(Ui.S(14), Ui.S(18));
            NameBox = new TextBox();
            NameBox.Location = new Point(Ui.S(110), Ui.S(15)); NameBox.Width = Ui.S(305);

            Label l2 = new Label();
            l2.Text = "Works on:"; l2.AutoSize = true; l2.Location = new Point(Ui.S(14), Ui.S(52));
            MatchBox = new TextBox();
            MatchBox.Location = new Point(Ui.S(110), Ui.S(49)); MatchBox.Width = Ui.S(305);

            Label hint = new Label();
            hint.AutoSize = false;
            hint.Location = new Point(Ui.S(110), Ui.S(76));
            hint.Size = new Size(Ui.S(305), Ui.S(64));
            hint.ForeColor = SystemColors.GrayText;
            hint.Text = "Words found in the Chrome / Edge tab title, separated by commas.\n" +
                        "e.g.  facebook, messenger     or     instagram\n" +
                        "Hotkeys in this set only work on matching tabs.";

            Label last = new Label();
            last.AutoSize = false;
            last.Location = new Point(Ui.S(14), Ui.S(146));
            last.Size = new Size(Ui.S(400), Ui.S(40));
            string t = string.IsNullOrEmpty(lastTabTitle) ? "(none yet - open Chrome or Edge first)" : "\"" + Trunc(lastTabTitle, 60) + "\"";
            last.Text = "Last browser tab you were on:\n" + t;

            Button ok = Ui.MakeButton("Ok", Ui.Check(), 0, 0);
            ok.Size = new Size(Ui.S(110), Ui.S(34));
            ok.Location = new Point(ClientSize.Width / 2 - Ui.S(125), ClientSize.Height - Ui.S(48));
            ok.Click += OnOk;
            Button cancel = Ui.MakeButton("Cancel", Ui.Cross(), 0, 0);
            cancel.Size = new Size(Ui.S(110), Ui.S(34));
            cancel.Location = new Point(ClientSize.Width / 2 + Ui.S(15), ClientSize.Height - Ui.S(48));
            cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = ok; CancelButton = cancel;

            Controls.AddRange(new Control[] { l1, NameBox, l2, MatchBox, hint, last, ok, cancel });

            if (s != null) { NameBox.Text = s.Name; MatchBox.Text = s.Match; }
        }

        static string Trunc(string s, int n) { return s.Length > n ? s.Substring(0, n) + "..." : s; }

        void OnOk(object sender, EventArgs e)
        {
            string name = NameBox.Text.Trim();
            if (name.Length == 0) { Warn("Please give the set a name, like Facebook."); NameBox.Focus(); return; }
            if (nameTaken(name)) { Warn("You already have a set called \"" + name + "\"."); NameBox.Focus(); return; }
            HotkeySet probe = new HotkeySet(); probe.Match = MatchBox.Text;
            if (probe.Keywords().Count == 0) { Warn("Type at least one word from the website's tab title, like facebook."); MatchBox.Focus(); return; }
            NameBox.Text = name;
            DialogResult = DialogResult.OK;
        }

        void Warn(string msg) { MessageBox.Show(this, msg, "Auto Typer", MessageBoxButtons.OK, MessageBoxIcon.Information); }
    }

    // ------------------------------------------------------------------ main window

    public class MainForm : Form
    {
        const string HintText = "Hint: Double-click an item to copy its text.";
        static readonly int[] Speeds = { 0, 5, 20, 50 };
        static readonly string[] SpeedNames = { "Instant", "Fast (5 ms / char)", "Normal (20 ms / char)", "Slow (50 ms / char)" };

        AppData data = new AppData();
        readonly string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AutoTyper");
        string DataPath { get { return Path.Combine(dataDir, "data.xml"); } }

        ListView list;
        ComboBox cboSet;
        Button btnAdd, btnDelete, btnEdit, btnPause, btnEditSet, btnDelSet, btnUpdate;
        ToolStripMenuItem miAutoUpdate;
        UpdateInfo pendingUpdate;
        bool updating;
        Label lblState;
        ToolStripStatusLabel lblHint, lblNow;
        NotifyIcon tray;
        ToolStripMenuItem miPause, miTopMost, miTray, miStartup, miTypeKeys, miTypePaste, trayPause;
        readonly List<ToolStripMenuItem> speedItems = new List<ToolStripMenuItem>();
        System.Windows.Forms.Timer hintTimer, watchTimer;

        // hotkey state
        int activeSet = -1;                        // index of the set whose hotkeys are registered right now
        readonly List<int> registered = new List<int>();
        readonly Dictionary<HotkeySet, HashSet<int>> failedBySet = new Dictionary<HotkeySet, HashSet<int>>();
        bool typing, paused;
        readonly bool startMinimized;

        // browser watching
        readonly Dictionary<uint, string> procNames = new Dictionary<uint, string>();
        string lastTabTitle = "";
        string nowText = "";

        public MainForm(bool startMinimized)
        {
            this.startMinimized = startMinimized;
            LoadData();
            if (needsSave) SaveData();
            BuildUi();
            ApplySettingsToUi();
            RefreshSets(0);
            Log.Add("Auto Typer " + Updater.Short(Updater.Current) + " started with " + data.Sets.Count + " set(s).");

            watchTimer = new System.Windows.Forms.Timer();
            watchTimer.Interval = 200;
            watchTimer.Tick += delegate { WatchForeground(); };
            watchTimer.Start();
        }

        HotkeySet CurrentSet
        {
            get
            {
                int i = cboSet == null ? -1 : cboSet.SelectedIndex;
                return i >= 0 && i < data.Sets.Count ? data.Sets[i] : null;
            }
        }

        // ---------------- UI construction

        void BuildUi()
        {
            Text = "Auto Typer " + Updater.Short(Updater.Current);
            Font = Ui.Font;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(Ui.S(700), Ui.S(430));
            MinimumSize = new Size(Ui.S(720), Ui.S(340));
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            // Menu
            MenuStrip menu = new MenuStrip();
            ToolStripMenuItem mFile = new ToolStripMenuItem("File(&F)");
            mFile.DropDownItems.Add("New Website Set...", null, delegate { NewSet(); });
            mFile.DropDownItems.Add(new ToolStripSeparator());
            mFile.DropDownItems.Add("Import Sets...", null, delegate { ImportSets(); });
            mFile.DropDownItems.Add("Export All Sets...", null, delegate { ExportSets(); });
            mFile.DropDownItems.Add(new ToolStripSeparator());
            mFile.DropDownItems.Add("Exit (stop Auto Typer)", null, delegate { ExitApp(); });

            ToolStripMenuItem mSet = new ToolStripMenuItem("Set(&E)");
            ToolStripMenuItem mSpeed = new ToolStripMenuItem("Typing Speed");
            for (int i = 0; i < Speeds.Length; i++)
            {
                int ms = Speeds[i];
                ToolStripMenuItem it = new ToolStripMenuItem(SpeedNames[i]);
                it.Tag = ms;
                it.Click += delegate { data.DelayMs = ms; SaveData(); ApplySettingsToUi(); };
                speedItems.Add(it);
                mSpeed.DropDownItems.Add(it);
            }
            ToolStripMenuItem mMethod = new ToolStripMenuItem("Typing Method");
            miTypeKeys = new ToolStripMenuItem("Type Letter by Letter (uses Typing Speed)");
            miTypeKeys.Click += delegate { data.UsePaste = false; SaveData(); ApplySettingsToUi(); };
            miTypePaste = new ToolStripMenuItem("Paste Instantly (recommended)");
            miTypePaste.Click += delegate { data.UsePaste = true; SaveData(); ApplySettingsToUi(); };
            mMethod.DropDownItems.Add(miTypeKeys);
            mMethod.DropDownItems.Add(miTypePaste);
            miPause = new ToolStripMenuItem("Pause All Hotkeys");
            miPause.ShortcutKeys = Keys.Control | Keys.P;
            miPause.Click += delegate { TogglePause(); };
            miStartup = new ToolStripMenuItem("Run When Windows Starts");
            miStartup.Click += delegate { SetStartup(!IsStartup()); ApplySettingsToUi(); };
            mSet.DropDownItems.Add(mSpeed);
            mSet.DropDownItems.Add(mMethod);
            mSet.DropDownItems.Add(new ToolStripSeparator());
            mSet.DropDownItems.Add(miPause);
            mSet.DropDownItems.Add(miStartup);

            ToolStripMenuItem mView = new ToolStripMenuItem("View(&V)");
            miTopMost = new ToolStripMenuItem("Always On Top");
            miTopMost.Click += delegate { data.TopMost = !data.TopMost; SaveData(); ApplySettingsToUi(); };
            miTray = new ToolStripMenuItem("Minimize To System Tray");
            miTray.Click += delegate { data.MinimizeToTray = !data.MinimizeToTray; SaveData(); ApplySettingsToUi(); };
            mView.DropDownItems.Add(miTopMost);
            mView.DropDownItems.Add(miTray);

            ToolStripMenuItem mHelp = new ToolStripMenuItem("Help(&H)");
            mHelp.DropDownItems.Add("How To Use", null, delegate { ShowHelp(); });
            mHelp.DropDownItems.Add("Activity Log (troubleshooting)...", null, delegate { using (LogForm f = new LogForm()) f.ShowDialog(this); });
            mHelp.DropDownItems.Add(new ToolStripSeparator());
            mHelp.DropDownItems.Add("Check for Updates...", null, delegate { CheckForUpdates(true); });
            miAutoUpdate = new ToolStripMenuItem("Check for Updates on Startup");
            miAutoUpdate.Click += delegate { data.AutoCheckUpdates = !data.AutoCheckUpdates; SaveData(); ApplySettingsToUi(); };
            mHelp.DropDownItems.Add(miAutoUpdate);
            mHelp.DropDownItems.Add("Open GitHub Page", null, delegate { OpenUrl("https://github.com/" + Updater.Repo); });
            mHelp.DropDownItems.Add(new ToolStripSeparator());
            mHelp.DropDownItems.Add("About", null, delegate
            {
                MessageBox.Show(this, "Auto Typer " + Updater.Short(Updater.Current) + "\n\nPress a hotkey on a website and the saved text is typed for you.\nEach website gets its own set of hotkeys.\n\nData file:\n" + DataPath,
                    "About Auto Typer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });

            menu.Items.Add(mFile); menu.Items.Add(mSet); menu.Items.Add(mView); menu.Items.Add(mHelp);
            MainMenuStrip = menu;

            // Website set bar
            Panel top = new Panel();
            top.Dock = DockStyle.Top;
            top.Height = Ui.S(42);
            Label lSet = new Label();
            lSet.Text = "Website set:"; lSet.AutoSize = true; lSet.Location = new Point(Ui.S(8), Ui.S(13));
            cboSet = new ComboBox();
            cboSet.DropDownStyle = ComboBoxStyle.DropDownList;
            cboSet.Location = new Point(Ui.S(84), Ui.S(9));
            cboSet.Width = Ui.S(250);
            cboSet.SelectedIndexChanged += delegate { RefreshList(-1); UpdateButtons(); };
            Button btnNewSet = SmallButton("New Set", 342);
            btnNewSet.Click += delegate { NewSet(); };
            btnEditSet = SmallButton("Edit Set", 424);
            btnEditSet.Click += delegate { EditSet(); };
            btnDelSet = SmallButton("Delete Set", 506);
            btnDelSet.Click += delegate { DeleteSet(); };
            top.Controls.AddRange(new Control[] { lSet, cboSet, btnNewSet, btnEditSet, btnDelSet });

            // List
            list = new ListView();
            list.View = View.Details;
            list.FullRowSelect = true;
            list.GridLines = true;
            list.HideSelection = false;
            list.MultiSelect = false;
            list.ShowItemToolTips = true;
            list.Dock = DockStyle.Fill;
            list.Columns.Add("NO.", Ui.S(50));
            list.Columns.Add("HotKey", Ui.S(120));
            list.Columns.Add("Text", Ui.S(380));
            list.DoubleClick += delegate { CopySelected(); };
            list.SelectedIndexChanged += delegate { UpdateButtons(); };
            list.ClientSizeChanged += delegate { FitTextColumn(); };
            list.KeyDown += OnListKeyDown;

            ContextMenuStrip ctx = new ContextMenuStrip();
            ToolStripItem cCopy = ctx.Items.Add("Copy Text", null, delegate { CopySelected(); });
            ToolStripItem cEdit = ctx.Items.Add("Edit...", null, delegate { EditSelected(); });
            ToolStripItem cDel = ctx.Items.Add("Delete", null, delegate { DeleteSelected(); });
            ctx.Items.Add(new ToolStripSeparator());
            ToolStripItem cUp = ctx.Items.Add("Move Up", null, delegate { MoveSelected(-1); });
            ToolStripItem cDown = ctx.Items.Add("Move Down", null, delegate { MoveSelected(1); });
            ctx.Items.Add(new ToolStripSeparator());
            ctx.Items.Add("Add New...", null, delegate { AddItem(); });
            ctx.Opening += delegate
            {
                int i = SelectedIndex();
                int n = CurrentSet == null ? 0 : CurrentSet.Items.Count;
                cCopy.Enabled = cEdit.Enabled = cDel.Enabled = i >= 0;
                cUp.Enabled = i > 0;
                cDown.Enabled = i >= 0 && i < n - 1;
            };
            list.ContextMenuStrip = ctx;

            // Bottom button bar
            Panel bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = Ui.S(54);
            btnAdd = Ui.MakeButton("Add", Ui.Check(), 8, 11);
            btnDelete = Ui.MakeButton("Delete", Ui.Cross(), 100, 11);
            btnEdit = Ui.MakeButton("Edit", Ui.Pencil(), 192, 11);
            btnPause = Ui.MakeButton("Pause", Ui.PauseIcon(false), 284, 11);
            btnAdd.Click += delegate { AddItem(); };
            btnDelete.Click += delegate { DeleteSelected(); };
            btnEdit.Click += delegate { EditSelected(); };
            btnPause.Click += delegate { TogglePause(); };
            btnUpdate = Ui.MakeButton("Check Update", Ui.UpdateIcon(), 376, 11);
            btnUpdate.Width = Ui.S(116);
            btnUpdate.Click += delegate { CheckForUpdates(true); };

            lblState = new Label();
            lblState.AutoSize = false;
            lblState.TextAlign = ContentAlignment.MiddleRight;
            lblState.AutoEllipsis = true;
            lblState.Size = new Size(Ui.S(190), Ui.S(32));
            lblState.Location = new Point(bottom.Width - Ui.S(200), Ui.S(11));
            lblState.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            lblState.Font = new Font(Ui.Font, FontStyle.Bold);

            bottom.Controls.AddRange(new Control[] { btnAdd, btnDelete, btnEdit, btnPause, btnUpdate, lblState });
            bottom.Resize += delegate { lblState.Left = bottom.ClientSize.Width - lblState.Width - Ui.S(10); };

            // Status bar
            StatusStrip status = new StatusStrip();
            lblHint = new ToolStripStatusLabel(HintText);
            lblHint.Spring = true;
            lblHint.TextAlign = ContentAlignment.MiddleLeft;
            lblNow = new ToolStripStatusLabel("");
            lblNow.ForeColor = SystemColors.GrayText;
            status.Items.Add(lblHint);
            status.Items.Add(lblNow);

            hintTimer = new System.Windows.Forms.Timer();
            hintTimer.Interval = 2500;
            hintTimer.Tick += delegate { hintTimer.Stop(); lblHint.Text = HintText; };

            // Dock order: fill control first, then edges (last added docks first)
            Controls.Add(list);
            Controls.Add(top);
            Controls.Add(bottom);
            Controls.Add(status);
            Controls.Add(menu);

            // Tray icon
            ContextMenuStrip trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("Show Auto Typer", null, delegate { RestoreFromTray(); });
            trayPause = new ToolStripMenuItem("Pause All Hotkeys");
            trayPause.Click += delegate { TogglePause(); };
            trayMenu.Items.Add(trayPause);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("Exit (stop Auto Typer)", null, delegate { ExitApp(); });

            tray = new NotifyIcon();
            tray.Icon = Icon ?? SystemIcons.Application;
            tray.Text = "Auto Typer";
            tray.ContextMenuStrip = trayMenu;
            tray.MouseClick += delegate (object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) RestoreFromTray(); };

            Shown += delegate
            {
                FitTextColumn();
                if (data.AutoCheckUpdates)
                {
                    System.Windows.Forms.Timer once = new System.Windows.Forms.Timer();
                    once.Interval = 4000;
                    once.Tick += delegate { once.Stop(); once.Dispose(); CheckForUpdates(false); };
                    once.Start();
                }
                if (startMinimized)
                {
                    if (data.MinimizeToTray) Hide();
                    else WindowState = FormWindowState.Minimized;
                }
            };
        }

        static Button SmallButton(string text, int x)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(Ui.S(x), Ui.S(8));
            b.Size = new Size(Ui.S(78), Ui.S(26));
            return b;
        }

        void FitTextColumn()
        {
            if (list.Columns.Count < 3) return;
            int w = list.ClientSize.Width - list.Columns[0].Width - list.Columns[1].Width;
            if (w > Ui.S(80)) list.Columns[2].Width = w;
        }

        void ApplySettingsToUi()
        {
            foreach (ToolStripMenuItem it in speedItems) it.Checked = (int)it.Tag == data.DelayMs;
            miTypeKeys.Checked = !data.UsePaste;
            miTypePaste.Checked = data.UsePaste;
            miTopMost.Checked = data.TopMost;
            miTray.Checked = data.MinimizeToTray;
            miStartup.Checked = IsStartup();
            miAutoUpdate.Checked = data.AutoCheckUpdates;
            TopMost = data.TopMost;
            tray.Visible = true;     // always shown: closing the window keeps the app running here
            UpdateStateUi();
        }

        void UpdateStateUi()
        {
            miPause.Checked = paused;
            trayPause.Checked = paused;
            btnPause.Text = paused ? "Resume" : "Pause";
            btnPause.Image = Ui.PauseIcon(paused);

            string state;
            if (paused) { state = "Hotkeys: PAUSED"; lblState.ForeColor = Color.FromArgb(200, 50, 50); }
            else if (activeSet >= 0) { state = "Active: " + data.Sets[activeSet].Name; lblState.ForeColor = Color.FromArgb(30, 140, 60); }
            else { state = "Waiting for a matching tab"; lblState.ForeColor = SystemColors.GrayText; }
            lblState.Text = state;

            string tip = "Auto Typer - " + state;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 60) + "..." : tip;
        }

        void UpdateButtons()
        {
            bool hasSet = CurrentSet != null;
            bool sel = SelectedIndex() >= 0;
            btnDelete.Enabled = sel;
            btnEdit.Enabled = sel;
            btnEditSet.Enabled = hasSet;
            btnDelSet.Enabled = hasSet;
        }

        void ShowHint(string msg)
        {
            lblHint.Text = msg;
            hintTimer.Stop();
            hintTimer.Start();
        }

        static string SetLabel(HotkeySet s)
        {
            return s.Name + "   (" + string.Join(", ", s.Keywords().ToArray()) + ")";
        }

        void RefreshSets(int select)
        {
            cboSet.BeginUpdate();
            cboSet.Items.Clear();
            foreach (HotkeySet s in data.Sets) cboSet.Items.Add(SetLabel(s));
            cboSet.EndUpdate();
            if (data.Sets.Count > 0) cboSet.SelectedIndex = Math.Max(0, Math.Min(select, data.Sets.Count - 1));
            else RefreshList(-1);
            UpdateButtons();
        }

        void RefreshList(int select)
        {
            if (select < 0) select = SelectedIndex();
            HotkeySet set = CurrentSet;
            HashSet<int> failed = null;
            if (set != null) failedBySet.TryGetValue(set, out failed);

            list.BeginUpdate();
            list.Items.Clear();
            if (set != null)
            {
                for (int i = 0; i < set.Items.Count; i++)
                {
                    Entry e = set.Items[i];
                    bool bad = failed != null && failed.Contains(i);
                    string hk = HK.Describe(e.Key, e.Mods);
                    if (bad) hk += "  (taken!)";
                    string preview = e.Text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\t', ' ');
                    if (preview.Length > 300) preview = preview.Substring(0, 300) + "...";
                    ListViewItem it = new ListViewItem(new string[] { (i + 1).ToString(), hk, preview });
                    if (bad)
                    {
                        it.ForeColor = Color.Firebrick;
                        it.ToolTipText = "Another program is already using this hotkey. Edit the item and choose a different one.";
                    }
                    list.Items.Add(it);
                }
                if (select >= 0 && select < list.Items.Count)
                {
                    list.Items[select].Selected = true;
                    list.Items[select].Focused = true;
                    list.EnsureVisible(select);
                }
            }
            list.EndUpdate();
            UpdateButtons();
        }

        int SelectedIndex()
        {
            return list != null && list.SelectedIndices.Count > 0 ? list.SelectedIndices[0] : -1;
        }

        // ---------------- website sets

        bool SetNameTaken(string name, HotkeySet except)
        {
            foreach (HotkeySet s in data.Sets)
                if (s != except && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        bool NewSet()
        {
            using (SetDialog d = new SetDialog(null, lastTabTitle, delegate (string n) { return SetNameTaken(n, null); }))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return false;
                HotkeySet s = new HotkeySet();
                s.Name = d.NameBox.Text; s.Match = d.MatchBox.Text.Trim();
                data.Sets.Add(s);
                SaveData();
                RefreshSets(data.Sets.Count - 1);
                ShowHint("Set \"" + s.Name + "\" created. Click Add to give it hotkeys.");
                return true;
            }
        }

        void EditSet()
        {
            HotkeySet s = CurrentSet;
            if (s == null) return;
            using (SetDialog d = new SetDialog(s, lastTabTitle, delegate (string n) { return SetNameTaken(n, s); }))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                s.Name = d.NameBox.Text; s.Match = d.MatchBox.Text.Trim();
                SaveData();
                RefreshSets(cboSet.SelectedIndex);
                ForceRecheck();
            }
        }

        void DeleteSet()
        {
            HotkeySet s = CurrentSet;
            if (s == null) return;
            string msg = "Delete the set \"" + s.Name + "\"" + (s.Items.Count > 0 ? " and its " + s.Items.Count + " hotkey(s)" : "") + "?";
            if (MessageBox.Show(this, msg, "Auto Typer", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            int idx = cboSet.SelectedIndex;
            data.Sets.Remove(s);
            failedBySet.Remove(s);
            SaveData();
            ForceRecheck();
            RefreshSets(idx);
        }

        // ---------------- item actions

        bool IsTaken(HotkeySet set, int key, uint mods, int exclude)
        {
            for (int i = 0; i < set.Items.Count; i++)
                if (i != exclude && set.Items[i].Key == key && set.Items[i].Mods == mods) return true;
            return false;
        }

        void AddItem()
        {
            if (CurrentSet == null)
            {
                MessageBox.Show(this, "First make a website set (for example \"Facebook\"), then add hotkeys to it.",
                    "Auto Typer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (!NewSet()) return;
            }
            HotkeySet set = CurrentSet;
            using (EditDialog d = new EditDialog(null, delegate (int k, uint m) { return IsTaken(set, k, m, -1); }))
            {
                d.Text = "Set Hotkey And Text  -  " + set.Name;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                Entry e = new Entry();
                e.Key = d.Hotkey.Key; e.Mods = d.Hotkey.Mods; e.Text = d.Body.Text;
                set.Items.Add(e);
                Changed(set.Items.Count - 1);
            }
        }

        void EditSelected()
        {
            HotkeySet set = CurrentSet;
            int idx = SelectedIndex();
            if (set == null || idx < 0) return;
            using (EditDialog d = new EditDialog(set.Items[idx], delegate (int k, uint m) { return IsTaken(set, k, m, idx); }))
            {
                d.Text = "Set Hotkey And Text  -  " + set.Name;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                Entry e = set.Items[idx];
                e.Key = d.Hotkey.Key; e.Mods = d.Hotkey.Mods; e.Text = d.Body.Text;
                Changed(idx);
            }
        }

        void DeleteSelected()
        {
            HotkeySet set = CurrentSet;
            int idx = SelectedIndex();
            if (set == null || idx < 0) return;
            if (MessageBox.Show(this, "Delete item " + (idx + 1) + "?", "Auto Typer", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            set.Items.RemoveAt(idx);
            Changed(Math.Min(idx, set.Items.Count - 1));
        }

        void MoveSelected(int dir)
        {
            HotkeySet set = CurrentSet;
            int idx = SelectedIndex();
            if (set == null) return;
            int to = idx + dir;
            if (idx < 0 || to < 0 || to >= set.Items.Count) return;
            Entry e = set.Items[idx];
            set.Items.RemoveAt(idx);
            set.Items.Insert(to, e);
            Changed(to);
        }

        void CopySelected()
        {
            HotkeySet set = CurrentSet;
            int idx = SelectedIndex();
            if (set == null || idx < 0) return;
            try
            {
                Clipboard.SetText(set.Items[idx].Text.Replace("\r\n", "\n").Replace("\n", "\r\n"));
                ShowHint("Copied item " + (idx + 1) + " to the clipboard.");
            }
            catch { ShowHint("Couldn't access the clipboard, try again."); }
        }

        void Changed(int select)
        {
            SaveData();
            if (CurrentSet != null) failedBySet.Remove(CurrentSet);
            ForceRecheck();
            RefreshList(select);
        }

        void OnListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; }
            else if (e.KeyCode == Keys.Enter) { EditSelected(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.C) { CopySelected(); e.Handled = true; }
            else if (e.Alt && e.KeyCode == Keys.Up) { MoveSelected(-1); e.Handled = true; }
            else if (e.Alt && e.KeyCode == Keys.Down) { MoveSelected(1); e.Handled = true; }
        }

        void TogglePause()
        {
            paused = !paused;
            ForceRecheck();
            UpdateStateUi();
            ShowHint(paused ? "All hotkeys paused. Your keys type normally everywhere." : "Hotkeys are back on for matching tabs.");
        }

        // ---------------- watching the active browser tab

        static string CleanTitle(string t)
        {
            // "Facebook - Google Chrome" / "Instagram - Profile 1 - Microsoft Edge" -> page title only
            for (int k = 0; k < 2; k++)
            {
                int i = t.LastIndexOf(" - ", StringComparison.Ordinal);
                if (i <= 0) break;
                string tail = t.Substring(i + 3);
                if (tail.IndexOf("Chrome", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    tail.IndexOf("Edge", StringComparison.OrdinalIgnoreCase) >= 0)
                    t = t.Substring(0, i);
                else break;
            }
            return t.Trim();
        }

        string ProcessName(uint pid)
        {
            string name;
            if (procNames.TryGetValue(pid, out name)) return name;
            try { using (System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById((int)pid)) name = p.ProcessName.ToLowerInvariant(); }
            catch { name = ""; }
            if (procNames.Count > 300) procNames.Clear();
            procNames[pid] = name;
            return name;
        }

        /// Returns the tab title if the foreground window is Chrome or Edge, otherwise null.
        string ForegroundBrowserTitle()
        {
            try
            {
                IntPtr h = Native.GetForegroundWindow();
                if (h == IntPtr.Zero) return null;
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                string pn = ProcessName(pid);
                if (pn != "chrome" && pn != "msedge") return null;
                int len = Native.GetWindowTextLength(h);
                if (len <= 0) return null;
                StringBuilder sb = new StringBuilder(len + 1);
                Native.GetWindowText(h, sb, sb.Capacity);
                return CleanTitle(sb.ToString());
            }
            catch { return null; }
        }

        void WatchForeground()
        {
            if (typing) return;
            string title = ForegroundBrowserTitle();
            if (!string.IsNullOrEmpty(title)) lastTabTitle = title;

            int match = -1;
            if (title != null && !paused)
                for (int i = 0; i < data.Sets.Count; i++)
                    if (data.Sets[i].Matches(title)) { match = i; break; }

            if (match != activeSet) ActivateSet(match);

            string now = title == null ? "" : "Tab: " + (title.Length > 32 ? title.Substring(0, 32) + "..." : title);
            if (now != nowText)
            {
                nowText = now; lblNow.Text = now;
                if (title != null)
                    Log.Add("Browser tab: \"" + title + "\"  ->  " + (match >= 0 ? "matches set \"" + data.Sets[match].Name + "\"" :
                        (paused ? "paused" : "no set matches (sets look for: " + AllKeywords() + ")")));
            }
        }

        string AllKeywords()
        {
            List<string> all = new List<string>();
            foreach (HotkeySet s in data.Sets) all.AddRange(s.Keywords());
            return all.Count == 0 ? "nothing - make a set first" : string.Join(", ", all.ToArray());
        }

        void ForceRecheck()
        {
            activeSet = -2;          // makes the next check re-register even if the same set still matches
            WatchForeground();
            if (activeSet == -2) ActivateSet(-1);
        }

        void ActivateSet(int setIndex)
        {
            UnregisterAll();
            activeSet = setIndex;
            if (setIndex >= 0 && !paused && IsHandleCreated)
            {
                HotkeySet set = data.Sets[setIndex];
                HashSet<int> failed = new HashSet<int>();
                for (int i = 0; i < set.Items.Count; i++)
                {
                    Entry e = set.Items[i];
                    if (e.Key == 0) continue;
                    bool ok = false;
                    try { ok = Native.RegisterHotKey(Handle, i + 1, e.Mods | HK.NOREPEAT, (uint)e.Key); } catch { }
                    if (ok) registered.Add(i + 1);
                    else
                    {
                        failed.Add(i);
                        Log.Add("  Could not register " + HK.Describe(e.Key, e.Mods) + " (item " + (i + 1) + "): another program already uses it");
                    }
                }
                if (!typing)
                    Log.Add("Set \"" + set.Name + "\" ON: " + registered.Count + " hotkey(s) ready" +
                        (set.Items.Count == 0 ? " - this set has no items yet, click Add" : ""));
                HashSet<int> before;
                bool changed = !failedBySet.TryGetValue(set, out before) || !before.SetEquals(failed);
                failedBySet[set] = failed;
                if (changed && set == CurrentSet) RefreshList(-1);
            }
            UpdateStateUi();
        }

        void UnregisterAll()
        {
            foreach (int id in registered)
            {
                try { Native.UnregisterHotKey(Handle, id); } catch { }
            }
            registered.Clear();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UnregisterAll();
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (Native.WM_SHOWME != 0 && m.Msg == Native.WM_SHOWME)
            {
                RestoreFromTray();
                return;
            }
            if (m.Msg == Native.WM_HOTKEY)
            {
                int idx = m.WParam.ToInt32() - 1;
                Log.Add("Hotkey pressed (item " + (idx + 1) + ")" + (typing ? " - ignored, still typing the last one" : ""));
                if (activeSet >= 0 && activeSet < data.Sets.Count && idx >= 0 && idx < data.Sets[activeSet].Items.Count)
                    TypeItem(data.Sets[activeSet].Items[idx]);
                return;
            }
            base.WndProc(ref m);
        }

        void TypeItem(Entry e)
        {
            if (typing || paused) return;
            typing = true;
            int keepSet = activeSet;
            UnregisterAll();   // so text containing a hotkey character can't re-trigger itself

            string text = e.Text;
            int key = e.Key;
            int delay = data.DelayMs;
            bool paste = data.UsePaste;

            Thread t = new Thread(delegate ()
            {
                try
                {
                    Typer.WaitForKeysUp(key);
                    Log.Add("  Typing " + text.Length + " character(s) by " + (paste ? "pasting" : "keystrokes") + "...");
                    string result = paste ? Typer.Paste(text) : Typer.Type(text, delay);
                    Log.Add("  Done. " + result);
                }
                catch (Exception ex) { Log.Add("  Typing failed: " + ex.Message); }
                finally
                {
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            typing = false;
                            ActivateSet(keepSet);     // put the hotkeys back, then re-check the tab
                            WatchForeground();
                        });
                    }
                    catch { typing = false; }
                }
            });
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        // ---------------- tray / window

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized && data.MinimizeToTray && tray != null)
            {
                Hide();
                tray.ShowBalloonTip(1500, "Auto Typer", "Still running in the tray. Your hotkeys keep working on matching tabs.", ToolTipIcon.Info);
            }
        }

        void RestoreFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            BringToFront();
            Activate();
        }

        void ExitApp()
        {
            reallyExit = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // X button: keep running in the tray (like the original app). Exit from the tray menu really quits.
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (!shownTrayTip)
                {
                    shownTrayTip = true;
                    tray.ShowBalloonTip(2500, "Auto Typer is still running",
                        "Your hotkeys keep working. Click the tray icon to open it, or right-click > Exit to stop it.", ToolTipIcon.Info);
                }
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (watchTimer != null) watchTimer.Stop();
            UnregisterAll();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            base.OnFormClosed(e);
        }

        // ---------------- updates

        void SetUpdateButton()
        {
            if (pendingUpdate != null)
            {
                btnUpdate.Text = "Update Now";
                btnUpdate.ForeColor = Color.FromArgb(20, 130, 50);
                btnUpdate.Font = new Font(Ui.Font, FontStyle.Bold);
            }
            else
            {
                btnUpdate.Text = "Check Update";
                btnUpdate.ForeColor = SystemColors.ControlText;
                btnUpdate.Font = Ui.Font;
            }
            btnUpdate.Enabled = !updating;
        }

        void CheckForUpdates(bool userAsked)
        {
            if (updating) return;
            updating = true;
            if (userAsked) { btnUpdate.Enabled = false; btnUpdate.Text = "Checking..."; }
            Thread t = new Thread(delegate ()
            {
                UpdateInfo info = null; Exception err = null;
                try { info = Updater.GetLatest(); } catch (Exception ex) { err = ex; }
                try { BeginInvoke((MethodInvoker)delegate { updating = false; OnUpdateChecked(info, err, userAsked); }); } catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        void OnUpdateChecked(UpdateInfo info, Exception err, bool userAsked)
        {
            Version cur = Updater.Current;
            bool newer = info != null && info.Version > cur;
            bool ready = newer && info.DownloadUrl.Length > 0;
            pendingUpdate = ready ? info : null;
            SetUpdateButton();

            if (!userAsked)
            {
                if (ready)
                {
                    ShowHint("Version " + Updater.Short(info.Version) + " is available. Click Update Now.");
                    if (!Visible && tray.Visible)
                        tray.ShowBalloonTip(3000, "Auto Typer update", "Version " + Updater.Short(info.Version) + " is available. Open Auto Typer and click Update Now.", ToolTipIcon.Info);
                }
                return;
            }

            if (err != null)
            {
                MessageBox.Show(this, "Couldn't check for updates. Check your internet connection and try again.\n\n" + err.Message,
                    "Check Update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (info == null)
            {
                MessageBox.Show(this, "No versions have been published on GitHub yet.\nYou're on " + Updater.Short(cur) + ".",
                    "Check Update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!newer)
            {
                MessageBox.Show(this, "You already have the latest version (" + Updater.Short(cur) + ").",
                    "Check Update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!ready)
            {
                MessageBox.Show(this, "Version " + Updater.Short(info.Version) + " exists, but its installer isn't uploaded yet (GitHub may still be building it).\nTry again in a few minutes.",
                    "Check Update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string notes = (info.Notes ?? "").Trim();
            if (notes.Length > 700) notes = notes.Substring(0, 700) + "...";
            string msg = "Version " + Updater.Short(info.Version) + " is available (you have " + Updater.Short(cur) + ").\n\n" +
                         (notes.Length > 0 ? "What's new:\n" + notes + "\n\n" : "") +
                         "Download and install it now?\nAuto Typer will close and reopen by itself. Your sets and hotkeys are kept.";
            if (MessageBox.Show(this, msg, "Update Available", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                DownloadAndInstall(info);
        }

        void DownloadAndInstall(UpdateInfo info)
        {
            string path = Path.Combine(Path.GetTempPath(), "AutoTyper-Setup-" + Updater.Short(info.Version) + ".exe");
            updating = true;
            btnUpdate.Enabled = false;
            btnUpdate.Text = "Downloading...";
            WebClient wc = Updater.Client();
            wc.DownloadProgressChanged += delegate (object s, DownloadProgressChangedEventArgs e)
            {
                btnUpdate.Text = "Downloading " + e.ProgressPercentage + "%";
            };
            wc.DownloadFileCompleted += delegate (object s, System.ComponentModel.AsyncCompletedEventArgs e)
            {
                wc.Dispose();
                updating = false;
                if (e.Error != null || e.Cancelled)
                {
                    SetUpdateButton();
                    MessageBox.Show(this, "The download failed. Please try again.\n\n" + (e.Error != null ? e.Error.Message : "Cancelled"),
                        "Update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                try
                {
                    Process.Start(path, "/S");      // silent install; the installer closes us and starts the new version
                }
                catch (Exception ex)
                {
                    SetUpdateButton();
                    MessageBox.Show(this, "Couldn't start the installer.\n\n" + ex.Message, "Update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                ExitApp();
            };
            wc.DownloadFileAsync(new Uri(info.DownloadUrl), path);
        }

        static void OpenUrl(string url)
        {
            try { Process.Start(url); } catch { }
        }

        // ---------------- persistence

        bool needsSave;
        bool reallyExit;          // false: the X button only hides the window to the tray
        bool shownTrayTip;

        void LoadData()
        {
            try
            {
                if (File.Exists(DataPath))
                {
                    using (FileStream fs = File.OpenRead(DataPath))
                        data = (AppData)new XmlSerializer(typeof(AppData)).Deserialize(fs);
                }
            }
            catch (Exception ex)
            {
                try { File.Copy(DataPath, DataPath + ".broken", true); } catch { }
                MessageBox.Show("Couldn't read your saved items, starting with an empty list.\nA backup was kept as data.xml.broken.\n\n" + ex.Message,
                    "Auto Typer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                data = new AppData();
            }
            if (data.Sets == null) data.Sets = new List<HotkeySet>();
            if (data.Items != null && data.Items.Count > 0)
            {
                // items from version 1.0 (no website sets yet)
                HotkeySet old = new HotkeySet();
                old.Name = "My old hotkeys";
                old.Items = data.Items;
                data.Sets.Insert(0, old);
            }
            data.Items = null;
            if (data.SettingsVersion < 2)
            {
                data.UsePaste = true;        // 1.2.2: whole text appears at once by default
                data.SettingsVersion = 2;
                needsSave = true;
            }
            foreach (HotkeySet s in data.Sets)
            {
                if (s.Items == null) s.Items = new List<Entry>();
                if (s.Name == null) s.Name = "";
                foreach (Entry e in s.Items) if (e.Text == null) e.Text = "";
            }
        }

        void SaveData()
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                string tmp = DataPath + ".tmp";
                using (FileStream fs = File.Create(tmp))
                    new XmlSerializer(typeof(AppData)).Serialize(fs, data);
                if (File.Exists(DataPath)) File.Delete(DataPath);
                File.Move(tmp, DataPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't save: " + ex.Message, "Auto Typer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void ExportSets()
        {
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Filter = "Auto Typer sets (*.xml)|*.xml";
                d.FileName = "AutoTyper-sets.xml";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    using (FileStream fs = File.Create(d.FileName))
                        new XmlSerializer(typeof(List<HotkeySet>)).Serialize(fs, data.Sets);
                    ShowHint("Exported " + data.Sets.Count + " set(s).");
                }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
        }

        void ImportSets()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Filter = "Auto Typer sets (*.xml)|*.xml";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    List<HotkeySet> sets;
                    try
                    {
                        using (FileStream fs = File.OpenRead(d.FileName))
                            sets = (List<HotkeySet>)new XmlSerializer(typeof(List<HotkeySet>)).Deserialize(fs);
                    }
                    catch (InvalidOperationException)
                    {
                        // a list exported from version 1.0
                        HotkeySet s = new HotkeySet();
                        s.Name = "Imported";
                        using (FileStream fs = File.OpenRead(d.FileName))
                            s.Items = (List<Entry>)new XmlSerializer(typeof(List<Entry>)).Deserialize(fs);
                        sets = new List<HotkeySet>();
                        sets.Add(s);
                    }
                    foreach (HotkeySet s in sets)
                    {
                        if (s.Items == null) s.Items = new List<Entry>();
                        foreach (Entry e in s.Items) if (e.Text == null) e.Text = "";
                        string baseName = string.IsNullOrEmpty(s.Name) ? "Imported" : s.Name;
                        string name = baseName; int n = 2;
                        while (SetNameTaken(name, null)) name = baseName + " (" + (n++) + ")";
                        s.Name = name;
                        data.Sets.Add(s);
                    }
                    SaveData();
                    RefreshSets(data.Sets.Count - 1);
                    ForceRecheck();
                    MessageBox.Show(this, "Imported " + sets.Count + " set(s).", "Import", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "Import failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
        }

        // ---------------- startup with Windows

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "AutoTyper";

        bool IsStartup()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(RunName) != null;
            }
            catch { return false; }
        }

        void SetStartup(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" /min");
                    else k.DeleteValue(RunName, false);
                }
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Auto Typer", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        void ShowHelp()
        {
            MessageBox.Show(this,
                "1. Click New Set. Name it (e.g. Facebook) and in \"Works on\" type words from that site's tab title,\n" +
                "    e.g. facebook, messenger\n" +
                "2. With that set selected, click Add. Press a hotkey in the Hotkey box, type your text, click Ok.\n" +
                "3. Make another set for each site (e.g. Instagram -> instagram).\n\n" +
                "Now open the site in Chrome or Edge and press the hotkey. Auto Typer switches sets by itself:\n" +
                "- On a Facebook tab only the Facebook set works.\n" +
                "- On an Instagram tab only the Instagram set works.\n" +
                "- On any other tab (YouTube etc.) no hotkeys are on, so keys type normally.\n\n" +
                "Tips\n" +
                "- The bottom-right shows which set is active. The status bar shows the last tab title, which helps you pick words.\n" +
                "- Different sets can reuse the same hotkey (8 on Facebook and 8 on Instagram can type different text).\n" +
                "- Double-click an item to copy its text. Pause (Ctrl + P) turns everything off.\n" +
                "- The X button hides Auto Typer to the tray (near the clock); it keeps working. To stop it: right-click the tray icon > Exit.\n" +
                "- If a site drops letters, choose Set > Typing Speed > Normal/Slow, or Set > Typing Method > Paste.\n" +
                "- Items shown in red: another program already owns that hotkey. Pick a different one.",
                "How To Use", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    // ------------------------------------------------------------------ entry point

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            try { Native.SetProcessDPIAware(); } catch { }
            try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) Ui.Scale = Math.Max(1f, g.DpiX / 96f); } catch { }

            bool created;
            using (Mutex m = new Mutex(true, "AutoTyper_SingleInstance_7f3c", out created))
            {
                if (!created)
                {
                    // already running (maybe hidden in the tray): ask that copy to show its window
                    try { Native.AllowSetForegroundWindow(-1); } catch { }
                    try { Native.PostMessage(Native.HWND_BROADCAST, Native.WM_SHOWME, IntPtr.Zero, IntPtr.Zero); } catch { }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                bool min = Array.Exists(args, delegate (string a) { return a.Equals("/min", StringComparison.OrdinalIgnoreCase); });
                Application.Run(new MainForm(min));
            }
        }
    }
}
