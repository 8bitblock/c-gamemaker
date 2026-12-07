using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace YomiPractice
{
    internal sealed class TrainerForm : Form
    {
        private static readonly Color Canvas = Color.FromArgb(24, 26, 32);
        private static readonly Color Surface = Color.FromArgb(35, 38, 47);
        private static readonly Color Edge = Color.FromArgb(77, 83, 97);
        private static readonly Color Ink = Color.FromArgb(239, 242, 248);
        private static readonly Color Muted = Color.FromArgb(184, 190, 204);
        private static readonly Color Accent = Color.FromArgb(139, 230, 216);
        private static readonly Color Problem = Color.FromArgb(255, 180, 154);

        private readonly TextBox gamePath = new TextBox();
        private readonly Button browse = MakeButton("Browse…");
        private readonly Button launch = MakeButton("Launch practice");
        private readonly RadioButton singleplayer = ModeButton("Singleplayer");
        private readonly RadioButton multiplayer = ModeButton("Multiplayer");
        private readonly RadioButton playerOne = new RadioButton();
        private readonly RadioButton playerTwo = new RadioButton();
        private readonly NumericUpDown health = new NumericUpDown();
        private readonly NumericUpDown supers = new NumericUpDown();
        private readonly NumericUpDown burstMeter = new NumericUpDown();
        private readonly NumericUpDown freeCancels = new NumericUpDown();
        private readonly ToolTip hints = new ToolTip();
        private readonly RichTextBox result = new RichTextBox();
        private readonly Label status = new Label();
        private readonly Timer monitor = new Timer();
        private readonly List<Button> commands = new List<Button>();
        private PracticeSession session;
        private bool busy;
        private bool closeWhenIdle;
        private int watchVersion;

        internal TrainerForm()
        {
            Text = "YOMI Hustle Practice Trainer";
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Canvas;
            ForeColor = Ink;
            Font = new Font("Segoe UI", 10F);
            MinimumSize = new Size(620, 410);
            ClientSize = new Size(800, 646);

            var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            Controls.Add(viewport);
            var layout = Grid(1);
            layout.Dock = DockStyle.Fill;
            layout.Padding = new Padding(22, 16, 22, 16);
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Rows(layout, 65, 77, 41, 276, 32);
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            viewport.Controls.Add(layout);
            layout.Controls.Add(Header(), 0, 0);
            layout.Controls.Add(LaunchControls(), 0, 1);
            var modes = Grid(3);
            modes.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
            modes.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
            modes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Rows(modes, 34);
            modes.Controls.Add(singleplayer, 0, 0);
            modes.Controls.Add(multiplayer, 1, 0);
            layout.Controls.Add(modes, 0, 2);
            var body = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            var offline = Grid(1);
            offline.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Rows(offline, 50, 226);
            offline.Controls.Add(FighterControls(), 0, 0);
            offline.Controls.Add(PracticeControls(), 0, 1);
            var online = MultiplayerControls();
            body.Controls.Add(offline);
            body.Controls.Add(online);
            layout.Controls.Add(body, 0, 3);
            layout.Controls.Add(Caption("Result"), 0, 4);
            result.Dock = DockStyle.Fill;
            result.Margin = Padding.Empty;
            result.ReadOnly = true;
            result.DetectUrls = false;
            result.ScrollBars = RichTextBoxScrollBars.Vertical;
            result.WordWrap = true;
            result.BorderStyle = BorderStyle.None;
            result.BackColor = Canvas;
            result.ForeColor = Muted;
            result.AccessibleName = "Practice result";
            layout.Controls.Add(result, 0, 5);

            Action changeMode = delegate
            {
                ++watchVersion;
                bool networkMode = multiplayer.Checked;
                offline.Visible = !networkMode;
                online.Visible = networkMode;
                layout.RowStyles[3].Height = networkMode ? 100 : 276;
                var contentSize = new Size(584, networkMode ? 430 : 606);
                viewport.AutoScrollMinSize = layout.MinimumSize = contentSize;
                foreach (var tab in new[] { singleplayer, multiplayer })
                {
                    tab.BackColor = tab.Checked ? Accent : Surface;
                    tab.ForeColor = tab.Checked ? Canvas : Ink;
                }
                RefreshControls();
                Display(ModeHint(), false);
            };
            singleplayer.Checked = true;
            multiplayer.CheckedChanged += delegate { changeMode(); };
            changeMode();
            browse.Click += delegate { ChooseGame(); };
            launch.Click += async delegate { await ToggleSessionAsync(); };
            monitor.Interval = 750;
            monitor.Tick += delegate { CheckSession(); };
            Shown += async delegate { await FindGameAsync(); };
            Display("Looking for HUSTLE in your Steam libraries.", false);
            RefreshControls();
        }

        private static TableLayoutPanel Grid(int columns)
        {
            return new TableLayoutPanel { ColumnCount = columns, Dock = DockStyle.Fill, Margin = Padding.Empty };
        }

        private static void Rows(TableLayoutPanel grid, params int[] heights)
        {
            foreach (int height in heights) grid.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        }

        private static Label Caption(string text)
        {
            return new Label {
                Text = text, AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                Margin = Padding.Empty, ForeColor = Ink, Font = new Font("Segoe UI", 10F, FontStyle.Bold)
            };
        }

        private static Button MakeButton(string title)
        {
            var button = new PracticeButton {
                Text = title, Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat, BackColor = Surface,
                ForeColor = Ink, Margin = new Padding(3), UseVisualStyleBackColor = false
            };
            button.FlatAppearance.BorderColor = Edge;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(54, 61, 72);
            return button;
        }

        private static RadioButton ModeButton(string title)
        {
            var tab = new RadioButton {
                Text = title, AccessibleName = title, Appearance = Appearance.Button,
                FlatStyle = FlatStyle.Flat, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
                UseVisualStyleBackColor = false, Margin = new Padding(0, 1, 5, 1)
            };
            tab.FlatAppearance.BorderColor = Edge;
            return tab;
        }

        // The system disabled text color can be nearly black on a custom dark surface.
        private sealed class PracticeButton : Button
        {
            protected override void OnPaint(PaintEventArgs e)
            {
                if (Enabled) { base.OnPaint(e); return; }
                e.Graphics.Clear(Surface);
                ControlPaint.DrawBorder(e.Graphics, ClientRectangle, Edge, ButtonBorderStyle.Solid);
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }

        private Control Header()
        {
            var grid = Grid(2);
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 166));
            Rows(grid, 39, 23);
            var title = Caption("YOMI Hustle");
            title.Font = new Font("Segoe UI", 23F, FontStyle.Bold);
            grid.Controls.Add(title, 0, 0);
            var subtitle = Caption("Practice trainer");
            subtitle.Font = new Font("Segoe UI", 10F);
            subtitle.ForeColor = Muted;
            grid.Controls.Add(subtitle, 0, 1);
            status.Dock = DockStyle.Fill;
            status.TextAlign = ContentAlignment.MiddleRight;
            status.AccessibleName = "Session status";
            status.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            grid.Controls.Add(status, 1, 0);
            return grid;
        }

        private Control LaunchControls()
        {
            var grid = Grid(3);
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 89));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 139));
            Rows(grid, 29, 40);
            var label = Caption("Game executable");
            grid.SetColumnSpan(label, 3);
            grid.Controls.Add(label, 0, 0);
            gamePath.AccessibleName = "Game executable path";
            gamePath.ReadOnly = true;
            gamePath.BorderStyle = BorderStyle.FixedSingle;
            gamePath.BackColor = Surface;
            gamePath.ForeColor = Ink;
            gamePath.Dock = DockStyle.Fill;
            gamePath.Margin = new Padding(0, 8, 5, 0);
            grid.Controls.Add(gamePath, 0, 1);
            grid.Controls.Add(browse, 1, 1);
            launch.BackColor = Accent;
            launch.ForeColor = Canvas;
            launch.FlatAppearance.BorderColor = Accent;
            launch.FlatAppearance.MouseOverBackColor = Color.FromArgb(170, 243, 231);
            grid.Controls.Add(launch, 2, 1);
            return grid;
        }

        private Control FighterControls()
        {
            var grid = Grid(6);
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 139));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
            Rows(grid, 40);
            grid.Controls.Add(Caption("Fighter"), 0, 0);
            playerOne.Text = "P1";
            playerTwo.Text = "P2";
            playerOne.Checked = true;
            playerOne.Dock = playerTwo.Dock = DockStyle.Fill;
            grid.Controls.Add(playerOne, 1, 0);
            grid.Controls.Add(playerTwo, 2, 0);
            grid.Controls.Add(ActionButton("Inspect fighter", "inspect", null), 4, 0);
            grid.Controls.Add(ActionButton("Inspect turn", "turn", null), 5, 0);
            return grid;
        }

        private Control MultiplayerControls()
        {
            var panel = Grid(3);
            panel.BackColor = Surface;
            panel.Padding = new Padding(10, 4, 10, 8);
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 177));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Rows(panel, 40, 42);
            var text = ValueLabel("Send ready with Lock In open. Use Show prediction in HUSTLE to try responses to the opponent’s move.");
            panel.Controls.Add(text, 0, 0);
            panel.SetColumnSpan(text, 3);
            panel.Controls.Add(ActionButton("Send ready", "mp-ready", null), 0, 1);
            panel.Controls.Add(ActionButton("Read opponent move", "mp-read", null), 1, 1);
            return panel;
        }

        private Button ActionButton(string title, string action, Func<int> amount)
        {
            var button = MakeButton(title);
            button.Click += async delegate { await ExecuteAsync(action, amount == null ? 0 : amount()); };
            commands.Add(button);
            return button;
        }

        private static void NumberBox(NumericUpDown input, string name, int min, int max, int value)
        {
            input.Minimum = min;
            input.Maximum = max;
            input.Value = value;
            input.Dock = DockStyle.Fill;
            input.BorderStyle = BorderStyle.FixedSingle;
            input.BackColor = Canvas;
            input.ForeColor = Ink;
            input.Margin = new Padding(3, 7, 3, 0);
            input.AccessibleName = name;
        }

        private Control Switches(string action, string setting, string hint)
        {
            var switches = Grid(2);
            switches.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            switches.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            var enable = ActionButton("On", action, () => 1);
            var disable = ActionButton("Off", action, () => 0);
            enable.AccessibleName = "Enable " + setting;
            disable.AccessibleName = "Disable " + setting;
            enable.AccessibleDescription = disable.AccessibleDescription = hint;
            hints.SetToolTip(enable, hint);
            hints.SetToolTip(disable, hint);
            switches.Controls.Add(enable, 0, 0);
            switches.Controls.Add(disable, 1, 0);
            return switches;
        }

        private void ValueRow(TableLayoutPanel values, int row, string label, NumericUpDown input,
            string buttonText, string action)
        {
            values.Controls.Add(ValueLabel(label), 0, row);
            values.Controls.Add(input, 1, row);
            values.Controls.Add(ActionButton(buttonText, action, () => (int)input.Value), 2, row);
        }

        private Control PracticeControls()
        {
            var cards = Grid(2);
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
            var values = Grid(3);
            values.BackColor = Surface;
            values.Padding = new Padding(10, 3, 8, 8);
            values.Margin = new Padding(0, 0, 5, 0);
            values.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            values.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62));
            values.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 107));
            Rows(values, 31, 36, 36, 36, 36, 36);
            var valuesTitle = Caption("Fighter values");
            values.Controls.Add(valuesTitle, 0, 0);
            values.SetColumnSpan(valuesTitle, 3);
            NumberBox(health, "Health percentage", 1, 100, 100);
            NumberBox(supers, "Super bars", 0, 9, 1);
            NumberBox(burstMeter, "Burst meter percentage", 0, 100, 100);
            NumberBox(freeCancels, "Free cancel count", 0, 2, 2);
            ValueRow(values, 1, "Health (%)", health, "Set health", "health");
            ValueRow(values, 2, "Super bars", supers, "Set super", "super");
            ValueRow(values, 3, "Burst meter (%)", burstMeter, "Set burst", "burst-meter");
            ValueRow(values, 4, "Free cancels", freeCancels, "Set cancels", "free-cancels");
            values.Controls.Add(ValueLabel("Infinite resources"), 0, 5);
            var switches = Switches("resources", "infinite resources", "Choose how the selected fighter spends resources.");
            values.Controls.Add(switches, 1, 5);
            values.SetColumnSpan(switches, 2);
            cards.Controls.Add(values, 0, 0);

            var refills = Grid(2);
            refills.BackColor = Surface;
            refills.Padding = new Padding(8, 3, 8, 8);
            refills.Margin = new Padding(5, 0, 0, 0);
            refills.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            refills.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            Rows(refills, 31, 36, 36, 36, 36, 36);
            var refillsTitle = Caption("Refill");
            refills.Controls.Add(refillsTitle, 0, 0);
            refills.SetColumnSpan(refillsTitle, 2);
            refills.Controls.Add(ActionButton("Burst", "burst", null), 0, 1);
            refills.Controls.Add(ActionButton("Air moves", "air", null), 1, 1);
            refills.Controls.Add(ActionButton("Free cancels", "cancels", null), 0, 2);
            refills.Controls.Add(ActionButton("Air option", "option", null), 1, 2);
            var defenseTitle = Caption("Defensive options");
            refills.Controls.Add(defenseTitle, 0, 3);
            refills.SetColumnSpan(defenseTitle, 2);
            refills.Controls.Add(ValueLabel("Directional influence"), 0, 4);
            refills.Controls.Add(Switches("di", "directional influence", "Affects the selected fighter's future directional influence inputs."), 1, 4);
            refills.Controls.Add(ValueLabel("Perfect parry assist"), 0, 5);
            refills.Controls.Add(Switches("parry", "perfect parry assist", "Applies when the selected fighter uses a block that can parry."), 1, 5);
            cards.Controls.Add(refills, 1, 0);
            return cards;
        }

        private static Label ValueLabel(string text)
        {
            var label = Caption(text);
            label.Font = new Font("Segoe UI", 9.5F);
            label.ForeColor = Muted;
            return label;
        }

        private void Display(string message, bool error)
        {
            result.ForeColor = error ? Problem : Ink;
            result.Text = message;
            result.Select(0, 0);
            result.ScrollToCaret();
        }

        private void RefreshControls()
        {
            bool linked = session != null;
            bool ready = gamePath.TextLength != 0;
            browse.Enabled = !busy && !linked;
            launch.Enabled = !busy && (linked || ready);
            launch.Text = linked ? "Detach" : multiplayer.Checked ? "Launch HUSTLE" : "Launch practice";
            singleplayer.Enabled = multiplayer.Enabled = !busy;
            foreach (Button command in commands) command.Enabled = linked && !busy;
            playerOne.Enabled = playerTwo.Enabled = health.Enabled = supers.Enabled =
                burstMeter.Enabled = freeCancels.Enabled = !busy;
            status.Text = busy ? "Working…" : linked ? "Game connected" : ready ? "Ready to launch" : "Select game";
            status.ForeColor = linked && !busy ? Accent : Muted;
            UseWaitCursor = busy;
        }

        private string ModeHint()
        {
            if (gamePath.TextLength == 0) return "Choose Browse and select YourOnlyMoveIsHUSTLE.exe.";
            if (multiplayer.Checked)
                return session == null ? "Launch HUSTLE here, then join a multiplayer match."
                    : "Join a multiplayer match and use Send ready on an open decision turn.";
            return session == null ? "Launch practice here, then start a Singleplayer match in HUSTLE."
                : "Start a Singleplayer match. Use Inspect turn to check both players, or select P1 or P2 for fighter controls.";
        }

        private void SetBusy(bool value)
        {
            busy = value;
            RefreshControls();
            if (!value && closeWhenIdle && !IsDisposed) BeginInvoke(new Action(Close));
        }

        private async Task FindGameAsync()
        {
            SetBusy(true);
            try
            {
                gamePath.Text = await Task.Run(() => GameLocator.FindInstalled()) ?? string.Empty;
                gamePath.Select(gamePath.TextLength, 0);
                gamePath.ScrollToCaret();
                Display(ModeHint(), false);
            }
            catch (Exception)
            {
                Display("Steam discovery was unavailable. Choose Browse and select YourOnlyMoveIsHUSTLE.exe.", false);
            }
            finally { SetBusy(false); }
        }

        private void ChooseGame()
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Title = "Select Your Only Move Is HUSTLE";
                dialog.Filter = "Your Only Move Is HUSTLE|YourOnlyMoveIsHUSTLE.exe";
                dialog.CheckFileExists = true;
                if (gamePath.TextLength != 0) dialog.InitialDirectory = Path.GetDirectoryName(gamePath.Text);
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                if (!GameLocator.HasGameFiles(dialog.FileName))
                {
                    Display("Choose YourOnlyMoveIsHUSTLE.exe in the folder containing YourOnlyMoveIsHUSTLE.pck.", true);
                    return;
                }
                gamePath.Text = dialog.FileName;
                gamePath.Select(gamePath.TextLength, 0);
                gamePath.ScrollToCaret();
                RefreshControls();
                Display(ModeHint(), false);
            }
        }

        private async Task ToggleSessionAsync()
        {
            if (busy) return;
            if (session != null)
            {
                ReleaseSession();
                Display("Detached. HUSTLE stays open. Close the game before launching a new session.", false);
                RefreshControls();
                return;
            }
            string exe = gamePath.Text;
            SetBusy(true);
            Display("Starting HUSTLE and connecting to the trainer…", false);
            try
            {
                session = await Task.Run(() => PracticeSession.Start(exe));
                monitor.Start();
                Display(ModeHint(), false);
            }
            catch (Exception ex) { Display(ex.Message, true); }
            finally { SetBusy(false); }
        }

        private async Task ExecuteAsync(string action, int amount)
        {
            if (busy || session == null) return;
            bool networkCommand = action == "mp-ready" || action == "mp-read";
            int side = networkCommand ? 0 : playerTwo.Checked ? 2 : 1;
            int watch = ++watchVersion;
            var target = session;
            bool failed = false;
            SetBusy(true);
            try
            {
                string reply = await target.ExecuteAsync(action, side, amount);
                Display(reply, false);
            }
            catch (Exception ex)
            {
                failed = true;
                Display(ex.Message, true);
            }
            finally
            {
                SetBusy(false);
                CheckSession(failed);
            }
            if (networkCommand && !failed && session == target && target.IsWaitingForOpponentMove)
                await WatchOpponentAsync(target, watch);
        }

        private async Task WatchOpponentAsync(PracticeSession target, int watch)
        {
            var elapsed = Stopwatch.StartNew();
            while (watch == watchVersion && target.IsWaitingForOpponentMove)
            {
                await Task.Delay(1000);
                if (watch != watchVersion || closeWhenIdle || IsDisposed) return;
                if (elapsed.Elapsed >= TimeSpan.FromMinutes(1))
                {
                    Display("Still waiting for the opponent. Select Read opponent move to check again.", false);
                    return;
                }
                try
                {
                    string reply = await target.ExecuteAsync("mp-read", 0, 0);
                    if (watch != watchVersion || IsDisposed) return;
                    if (result.Text != reply) Display(reply, false);
                }
                catch (Exception ex)
                {
                    if (watch == watchVersion && !IsDisposed)
                    {
                        Display(ex.Message, true);
                        CheckSession(true);
                    }
                    return;
                }
            }
        }

        private void CheckSession(bool keepResult = false)
        {
            if (busy || session == null || session.IsRunning) return;
            ReleaseSession();
            if (!keepResult)
                Display("The trainer connection ended. Close HUSTLE if it is still open, then launch it again here.", false);
            RefreshControls();
        }

        private void ReleaseSession()
        {
            ++watchVersion;
            monitor.Stop();
            if (session != null) session.Dispose();
            session = null;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy && e.CloseReason == CloseReason.UserClosing)
            {
                closeWhenIdle = true;
                e.Cancel = true;
                Display("Finishing the current operation before closing.", false);
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            ReleaseSession();
            hints.Dispose();
            monitor.Dispose();
            base.OnFormClosed(e);
        }
    }
}
