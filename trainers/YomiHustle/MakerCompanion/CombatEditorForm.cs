using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace YomiMaker
{
    internal sealed class CombatEditorForm : Form
    {
        private const string FollowMove = "Follow in-game selection";
        private static readonly Color Surface = Color.FromArgb(33, 39, 48);
        private static readonly Color Ink = Color.FromArgb(237, 240, 244);
        private static readonly Color Muted = Color.FromArgb(174, 186, 198);
        private readonly Func<string, string> execute;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly SemaphoreSlim requests = new SemaphoreSlim(1, 1);
        private readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer { Interval = 450 };
        private readonly ComboBox seat = Choice("Fighter");
        private readonly ComboBox move = Choice("Attack selection");
        private readonly ComboBox box = Choice("Attack hitbox");
        private readonly Dictionary<string, string> moveNames = new Dictionary<string, string>();
        private readonly CombatCanvas canvas = new CombatCanvas();
        private readonly Label title = Caption("", Ink, 18);
        private readonly Label status = Caption("Connecting to the local match…", Muted, 9);
        private readonly Label canvasHint = Caption("Drag a box to move it. Drag a corner to resize.", Muted, 9);
        private readonly RadioButton attackLayer = Layer("Attack hitbox", CombatCanvas.AttackColor);
        private readonly RadioButton bodyLayer = Layer("Fighter hurtbox", CombatCanvas.BodyColor);
        private readonly CheckBox attackOn = Switch("Attack hitbox override");
        private readonly CheckBox bodyOn = Switch("Fighter hurtbox override");
        private readonly CheckBox timingOn = Switch("Hit timing override");
        private readonly NumericUpDown x = Number("Center X", -8192, 8192);
        private readonly NumericUpDown y = Number("Center Y", -8192, 8192);
        private readonly NumericUpDown halfW = Number("Half-width", 0, 8192);
        private readonly NumericUpDown halfH = Number("Half-height", 0, 8192);
        private readonly NumericUpDown start = Number("First active frame", 0, 9999);
        private readonly NumericUpDown duration = Number("Active frames", 1, 9999);
        private readonly Button applyShape = ActionButton("Apply box");
        private readonly Button applyTiming = ActionButton("Apply timing");
        private readonly Panel settings = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        private CombatSnapshot view;
        private bool rendering, writing, reading, geometryDraft, timingDraft, preferBody;
        private int generation;
        private string editNotice;

        internal CombatEditorForm(int side, Func<string, string> execute)
        {
            this.execute = execute;
            Text = "HUSTLE · Combat editor";
            Name = "HustleCombatEditor";
            Font = new Font("Segoe UI", 9);
            BackColor = Surface;
            ForeColor = Ink;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(890, 610);
            MinimumSize = new Size(740, 575);
            StartPosition = FormStartPosition.CenterScreen;
            seat.Items.AddRange(new object[] { "Player 1", "Player 2" });
            box.DropDownWidth = 440;
            move.Items.Add(FollowMove);
            move.SelectedIndex = 0;
            seat.SelectedIndex = side == 2 ? 1 : 0;
            attackLayer.Checked = true;
            BuildLayout();
            canvas.SelectLayer = body => { bodyLayer.Checked = body; attackLayer.Checked = !body; };
            canvas.Commit = (body, shape) => SaveShape(body, shape);
            seat.SelectedIndexChanged += delegate {
                rendering = true;
                move.SelectedIndex = 0;
                rendering = false;
                ChangeSelection(true);
            };
            move.SelectedIndexChanged += delegate { ChangeSelection(true); };
            box.SelectedIndexChanged += delegate { ChangeSelection(false); };
            bodyLayer.CheckedChanged += delegate {
                if (!rendering) { preferBody = bodyLayer.Checked; geometryDraft = false; Render(); }
            };
            foreach (var value in new[] { x, y, halfW, halfH })
            {
                value.TextChanged += delegate { if (!rendering) geometryDraft = true; };
                value.ValueChanged += delegate { if (!rendering) geometryDraft = true; };
            }
            foreach (var value in new[] { start, duration })
            {
                value.TextChanged += delegate { if (!rendering) timingDraft = true; };
                value.ValueChanged += delegate { if (!rendering) timingDraft = true; };
            }
            attackOn.CheckedChanged += delegate { Toggle("attack", attackOn); };
            bodyOn.CheckedChanged += delegate { Toggle("hurtbox", bodyOn); };
            timingOn.CheckedChanged += delegate { Toggle("timing", timingOn); };
            applyShape.Click += delegate { SaveShape(bodyLayer.Checked, new CombatShape {
                x = (int)x.Value, y = (int)y.Value, width = (int)halfW.Value, height = (int)halfH.Value }); };
            applyTiming.Click += delegate { Save("timing", new Dictionary<string, object> {
                { "start", (int)start.Value }, { "duration", (int)duration.Value }, { "enabled", true } }); };
            poll.Tick += delegate { Inspect(); };
            Shown += delegate { poll.Start(); Inspect(); };
            FormClosed += delegate { poll.Stop(); poll.Dispose(); };
        }

        internal void SelectSeat(int side) { seat.SelectedIndex = side == 2 ? 1 : 0; }

        private static ComboBox Choice(string name)
        {
            return new ComboBox { AccessibleName = name, Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(51, 59, 71), ForeColor = Ink, IntegralHeight = false, DropDownHeight = 250 };
        }

        private static NumericUpDown Number(string name, int min, int max)
        {
            return new NumericUpDown { AccessibleName = name, Minimum = min, Maximum = max, Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(48, 56, 67), ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle };
        }

        private static Label Caption(string text, Color color, float size)
        {
            return new Label { Text = text, Font = new Font("Segoe UI", size), ForeColor = color, Dock = DockStyle.Fill,
                AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        }

        private static CheckBox Switch(string text)
        {
            return new CheckBox { Text = text, AccessibleName = text, Dock = DockStyle.Fill, ForeColor = Ink, AutoSize = true };
        }

        private static RadioButton Layer(string text, Color color)
        {
            return new RadioButton { Text = text, AccessibleName = "Select " + text, ForeColor = color, AutoSize = true,
                Margin = new Padding(0, 7, 15, 0) };
        }

        private static Button ActionButton(string text)
        {
            return new Button { Text = text, Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat, ForeColor = Ink,
                BackColor = Color.FromArgb(54, 67, 81), Margin = new Padding(0, 3, 0, 2) };
        }

        private static TableLayoutPanel Stack()
        {
            return new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Margin = Padding.Empty, Padding = Padding.Empty };
        }

        private static void Row(TableLayoutPanel t, Control c, float height)
        {
            int row = t.RowStyles.Count;
            t.RowCount = row + 1;
            t.RowStyles.Add(new RowStyle(height < 0 ? SizeType.Percent : SizeType.Absolute, height < 0 ? 100 : height));
            t.Controls.Add(c, 0, row);
        }

        private static TableLayoutPanel Pair(Control a, Control b, int firstPercent)
        {
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, firstPercent));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100 - firstPercent));
            grid.Controls.Add(a, 0, 0); grid.Controls.Add(b, 1, 0);
            return grid;
        }

        private static TableLayoutPanel Field(string label, Control value)
        {
            var group = Stack();
            group.Padding = new Padding(0, 0, 8, 0);
            Row(group, Caption(label, Muted, 9), 20); Row(group, value, 28);
            return group;
        }

        private void BuildLayout()
        {
            var page = Stack();
            page.Padding = new Padding(16, 8, 16, 8);
            Controls.Add(page);
            title.Text = "Combat editor";
            Row(page, title, 42);
            Row(page, Pair(Field("Fighter", seat), Pair(Field("Move", move), Field("Hitbox", box), 56), 19), 60);
            var work = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, Margin = Padding.Empty };
            work.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            work.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 266));
            var drawing = Stack();
            var legend = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
            legend.Controls.Add(attackLayer); legend.Controls.Add(bodyLayer);
            Row(drawing, legend, 34);
            canvas.Dock = DockStyle.Fill;
            Row(drawing, canvas, -1);
            Row(drawing, canvasHint, 30);
            work.Controls.Add(drawing, 0, 0);
            var panel = Stack();
            panel.Dock = DockStyle.Top;
            panel.Height = 372;
            panel.Padding = new Padding(14, 0, 0, 0);
            Row(panel, Caption("Box geometry", Ink, 12), 30);
            Row(panel, attackOn, 26); Row(panel, bodyOn, 26);
            Row(panel, Pair(Field("Center X", x), Field("Center Y", y), 50), 50);
            Row(panel, Pair(Field("Half-width", halfW), Field("Half-height", halfH), 50), 50);
            Row(panel, applyShape, 34);
            var timingTitle = Caption("Hit frames", Ink, 12);
            timingTitle.Padding = new Padding(0, 9, 0, 0);
            Row(panel, timingTitle, 46);
            Row(panel, timingOn, 26);
            Row(panel, Pair(Field("First active frame", start), Field("Active frames", duration), 50), 50);
            Row(panel, applyTiming, 34);
            settings.Controls.Add(panel);
            work.Controls.Add(settings, 1, 0);
            Row(page, work, -1);
            Row(page, status, 36);
            Render();
        }

        private void ChangeSelection(bool firstBox)
        {
            if (rendering) return;
            if (firstBox && box.Items.Count > 0)
            {
                rendering = true;
                box.SelectedIndex = 0;
                rendering = false;
            }
            generation++;
            view = null;
            geometryDraft = timingDraft = false;
            editNotice = null;
            Render();
            Inspect();
        }

        private Dictionary<string,object> Request(string op)
        {
            string selected = "";
            if (move.SelectedIndex > 0) moveNames.TryGetValue((string)move.SelectedItem, out selected);
            return new Dictionary<string,object> { { "op", op }, { "seat", seat.SelectedIndex + 1 },
                { "move", selected ?? "" }, { "box", Math.Max(box.SelectedIndex, 0) } };
        }

        private async Task<CombatSnapshot> Exchange(Dictionary<string,object> request)
        {
            string line = json.Serialize(request);
            await requests.WaitAsync();
            try
            {
                string data = await Task.Run(() => execute(line));
                return json.Deserialize<CombatSnapshot>(data);
            }
            finally { requests.Release(); }
        }

        private async void Inspect()
        {
            if (reading || writing || canvas.Dragging || IsDisposed || Disposing || !IsHandleCreated) return;
            int stamp = generation;
            reading = true;
            try
            {
                var query = Request("inspect");
                if (canvas.SpriteKey != null) query["spriteKey"] = canvas.SpriteKey;
                var next = await Exchange(query);
                if (!IsDisposed && stamp == generation && !canvas.Dragging && !writing) Accept(next);
            }
            catch (Exception e)
            {
                if (!IsDisposed && stamp == generation) { view = null; Render(); status.Text = e.GetBaseException().Message; }
            }
            finally { reading = false; }
        }

        private void Accept(CombatSnapshot next)
        {
            if (next == null || next.seat != seat.SelectedIndex + 1) return;
            if (view == null || next.token != view.token)
            {
                geometryDraft = timingDraft = false;
                editNotice = null;
            }
            view = next;
            Render();
            status.Text = editNotice ?? (view.Attack == null ? "No attack box available for this move. Choose another move or preview a spawned attack in HUSTLE." :
                "Live local match · Dragging or applying a value enables that override.");
        }

        private void SaveShape(bool body, CombatShape shape)
        {
            Save(body ? "hurtbox" : "attack", new Dictionary<string,object> { { "enabled", true }, { "x", shape.x },
                { "y", shape.y }, { "width", shape.width }, { "height", shape.height } });
        }

        private void Toggle(string kind, CheckBox control)
        {
            if (!rendering) Save(kind, new Dictionary<string,object> { { "enabled", control.Checked } }, "toggle");
        }

        private async void Save(string kind, Dictionary<string,object> values, string op = "set")
        {
            if (view == null || writing || rendering) return;
            var query = Request(op);
            query["gameId"] = view.gameId; query["expectedMove"] = view.move; query["token"] = view.token; query["kind"] = kind;
            foreach (var pair in values) query[pair.Key] = pair.Value;
            int stamp = ++generation;
            writing = true;
            canvas.Busy = true;
            settings.Enabled = seat.Enabled = move.Enabled = box.Enabled = false;
            try
            {
                var next = await Exchange(query);
                if (IsDisposed || stamp != generation) return;
                if (kind == "timing") timingDraft = false;
                else if (bodyLayer.Checked == (kind == "hurtbox")) geometryDraft = false;
                string label = kind == "timing" ? "Hit timing" : kind == "attack" ? "Attack hitbox" : "Fighter hurtbox";
                Accept(next);
                editNotice = label + ((bool)values["enabled"] ? " override applied." : " override off. Original values restored.");
                status.Text = editNotice;
            }
            catch (Exception e)
            {
                if (!IsDisposed) { editNotice = e.GetBaseException().Message; status.Text = editNotice; }
            }
            finally
            {
                writing = false;
                if (!IsDisposed)
                {
                    canvas.Busy = false;
                    seat.Enabled = move.Enabled = true;
                    Render();
                }
            }
        }

        private static void Choices(ComboBox combo, string[] items, string selection)
        {
            if (!combo.Items.Cast<string>().SequenceEqual(items))
            {
                combo.BeginUpdate();
                try { combo.Items.Clear(); combo.Items.AddRange(items); }
                finally { combo.EndUpdate(); }
            }
            int index = Array.IndexOf(items, selection);
            combo.SelectedIndex = index < 0 && items.Length > 0 ? 0 : index;
        }

        private static void ShowNumber(NumericUpDown field, int value)
        {
            decimal next = Math.Min(field.Maximum, Math.Max(field.Minimum, value));
            if (field.Value != next) field.Value = next;
        }

        private string MoveLabel(string name)
        {
            string label;
            if (view.moveLabels == null || !view.moveLabels.TryGetValue(name, out label) ||
                String.IsNullOrWhiteSpace(label) || label == name) return name;
            return label + " (" + name + ")";
        }

        private void Render()
        {
            rendering = true;
            try
            {
                bool ready = view != null;
                settings.Enabled = ready && !writing;
                bool strike = ready && view.Attack != null;
                box.Enabled = strike && !writing;
                if (ready)
                {
                    title.Text = view.fighter + "  /  " + MoveLabel(view.move);
                    moveNames.Clear();
                    foreach (var name in view.moves ?? new string[0]) moveNames[MoveLabel(name)] = name;
                    Choices(move, new[] { FollowMove }.Concat(moveNames.Keys.OrderBy(label => label, StringComparer.CurrentCultureIgnoreCase)).ToArray(), move.SelectedItem as string);
                    string[] names = (view.boxes ?? new AttackShape[0]).Select(b => (b.index + 1) + " · " + b.name).ToArray();
                    Choices(box, names, strike && view.box >= 0 && view.box < names.Length ? names[view.box] : null);
                    bodyLayer.Checked = !strike || preferBody;
                    attackLayer.Checked = !bodyLayer.Checked;
                }
                else title.Text = "Combat editor";
                canvas.EditingBody = bodyLayer.Checked;
                canvas.Display(view);
                canvasHint.Text = strike && view.Attack.projectile && !bodyLayer.Checked ?
                    "Projectile origin · Drag the box or a corner. Timing uses projectile state frames." :
                    "Drag a box to move it. Drag a corner to resize.";
                attackLayer.Enabled = strike;
                attackOn.Enabled = timingOn.Enabled = strike;
                bodyOn.Enabled = ready && view.hurtbox != null;
                attackOn.Checked = strike && view.Attack.attackEnabled;
                timingOn.Checked = strike && view.Attack.timingEnabled;
                bodyOn.Checked = ready && view.hurtbox != null && view.hurtbox.enabled;
                var shape = !ready ? null : bodyLayer.Checked ? (CombatShape)view.hurtbox : view.Attack;
                x.Enabled = y.Enabled = halfW.Enabled = halfH.Enabled = shape != null;
                start.Enabled = duration.Enabled = strike;
                applyShape.Enabled = shape != null;
                applyTiming.Enabled = strike;
                if (shape != null && !geometryDraft)
                {
                    ShowNumber(x, shape.x); ShowNumber(y, shape.y); ShowNumber(halfW, shape.width); ShowNumber(halfH, shape.height);
                }
                if (!timingDraft && strike) { ShowNumber(start, view.Attack.start); ShowNumber(duration, view.Attack.duration); }
            }
            finally { rendering = false; }
        }
    }
}
