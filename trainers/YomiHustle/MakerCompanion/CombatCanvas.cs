using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace YomiMaker
{
    // Coordinates are relative to the fighter's feet. HUSTLE stores half-extents.
    internal class CombatShape
    {
        public int x { get; set; }
        public int y { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public CombatShape Copy() { return (CombatShape)MemberwiseClone(); }
    }

    internal sealed class HurtShape : CombatShape { public bool enabled { get; set; } }
    internal sealed class AttackShape : CombatShape
    {
        public int index { get; set; }
        public string name { get; set; }
        public int start { get; set; }
        public int duration { get; set; }
        public bool attackEnabled { get; set; }
        public bool timingEnabled { get; set; }
        public bool projectile { get; set; }
    }

    internal sealed class CombatSprite
    {
        public string key { get; set; }
        public string png { get; set; }
        public float left { get; set; }
        public float top { get; set; }
        public float width { get; set; }
        public float height { get; set; }
    }

    internal sealed class CombatSnapshot
    {
        public int seat { get; set; }
        public long gameId { get; set; }
        public string token { get; set; }
        public int facing { get; set; }
        public string fighter { get; set; }
        public string move { get; set; }
        public string[] moves { get; set; }
        public Dictionary<string, string> moveLabels { get; set; }
        public int box { get; set; }
        public AttackShape[] boxes { get; set; }
        public HurtShape hurtbox { get; set; }
        public CombatSprite sprite { get; set; }
        public CombatSprite fighterSprite { get; set; }
        public int fighterFacing { get; set; }
        public AttackShape Attack
        {
            get { return boxes == null ? null : Array.Find(boxes, b => b.index == box); }
        }
    }

    internal sealed class CombatCanvas : Control
    {
        internal static readonly Color BodyColor = Color.FromArgb(91, 213, 231);
        internal static readonly Color AttackColor = Color.FromArgb(255, 153, 95);
        internal Action<bool> SelectLayer;
        internal Action<bool, CombatShape> Commit;
        internal bool EditingBody = false;
        internal bool Busy;
        internal bool Dragging { get { return draft != null; } }
        internal string SpriteKey { get; private set; }

        private CombatSnapshot view;
        private Image sprite;
        private CombatShape draft, initial;
        private Point anchor;
        private int corner = -1;
        private float scale = 4, originX, originY;

        internal CombatCanvas()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Color.FromArgb(22, 27, 34);
            ForeColor = Color.Gainsboro;
            AccessibleName = "Combat box canvas";
            TabStop = true;
        }

        internal void Display(CombatSnapshot next)
        {
            if (Dragging) return;
            view = next;
            var frame = CurrentSprite;
            if (frame == null || frame.key != SpriteKey || sprite == null)
            {
                if (sprite != null) sprite.Dispose();
                sprite = null;
                SpriteKey = null;
                if (frame != null && !String.IsNullOrEmpty(frame.png))
                {
                    using (var stream = new MemoryStream(Convert.FromBase64String(frame.png)))
                    using (var decoded = Image.FromStream(stream))
                        sprite = new Bitmap(decoded);
                    SpriteKey = frame.key;
                }
            }
            Invalidate();
        }

        private bool Projectile { get { return view != null && view.Attack != null && view.Attack.projectile; } }
        private CombatSprite CurrentSprite { get { return view == null ? null : Projectile && EditingBody ? view.fighterSprite : view.sprite; } }
        private int Facing { get { return view != null && (Projectile && EditingBody ? view.fighterFacing : view.facing) < 0 ? -1 : 1; } }
        private RectangleF BoundsOf(CombatShape box)
        {
            float cx = originX + Facing * box.x * scale;
            float cy = originY + box.y * scale;
            return new RectangleF(cx - box.width * scale, cy - box.height * scale,
                Math.Max(1, box.width * 2 * scale), Math.Max(1, box.height * 2 * scale));
        }

        private void Fit()
        {
            float left = -38, right = 38, top = -62, bottom = 10;
            if (view != null)
            {
                foreach (var box in new[] { Shape(true), Shape(false) })
                {
                    if (box == null) continue;
                    left = Math.Min(left, Facing * box.x - box.width);
                    right = Math.Max(right, Facing * box.x + box.width);
                    top = Math.Min(top, box.y - box.height);
                    bottom = Math.Max(bottom, box.y + box.height);
                }
                var pose = CurrentSprite;
                if (pose != null && sprite != null)
                {
                    float spriteLeft = Facing == 1 ? pose.left : -pose.left - pose.width;
                    left = Math.Min(left, spriteLeft);
                    right = Math.Max(right, spriteLeft + pose.width);
                    top = Math.Min(top, pose.top);
                    bottom = Math.Max(bottom, pose.top + pose.height);
                }
            }
            scale = Math.Max(.002f, Math.Min(8, Math.Min((ClientSize.Width - 46) / (right - left),
                (ClientSize.Height - 42) / (bottom - top))));
            originX = (ClientSize.Width - (left + right) * scale) / 2;
            originY = (ClientSize.Height - (top + bottom) * scale) / 2;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            if (!Dragging) Fit();
            float grid = 8 * scale;
            while (grid < 16) grid *= 2;
            using (var pen = new Pen(Color.FromArgb(42, 51, 62)))
            {
                for (float x = originX % grid; x < Width; x += grid) g.DrawLine(pen, x, 0, x, Height);
                for (float y = originY % grid; y < Height; y += grid) g.DrawLine(pen, 0, y, Width, y);
                pen.Color = Color.FromArgb(83, 99, 115);
                g.DrawLine(pen, 0, originY, Width, originY);
                g.DrawLine(pen, originX, originY - 5, originX, originY + 5);
            }
            if (view == null) return;
            if (sprite != null && CurrentSprite != null)
            {
                var s = CurrentSprite;
                var saved = g.Save();
                g.TranslateTransform(originX, originY);
                g.ScaleTransform(Facing * scale, scale);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(sprite, new RectangleF(s.left, s.top, s.width, s.height));
                g.Restore(saved);
            }
            PaintBox(g, !EditingBody, false);
            PaintBox(g, EditingBody, true);
        }

        private CombatShape Shape(bool body)
        {
            // A spawned object's origin can move independently of its owner.
            if (Projectile && body != EditingBody) return null;
            return body ? (CombatShape)view.hurtbox : view.Attack;
        }
        private static PointF Corner(RectangleF r, int i)
        {
            return new PointF((i & 1) == 0 ? r.Left : r.Right, i < 2 ? r.Top : r.Bottom);
        }

        private void PaintBox(Graphics g, bool body, bool selected)
        {
            var shape = selected && draft != null ? draft : Shape(body);
            if (shape == null) return;
            var rect = BoundsOf(shape);
            var color = body ? BodyColor : AttackColor;
            using (var fill = new SolidBrush(Color.FromArgb(selected ? 48 : 22, color)))
            using (var edge = new Pen(color, selected ? 2 : 1))
            using (var handle = new SolidBrush(color))
            {
                g.FillRectangle(fill, rect);
                g.DrawRectangle(edge, rect.X, rect.Y, rect.Width, rect.Height);
                if (selected)
                    for (int i = 0; i < 4; i++)
                    {
                        var p = Corner(rect, i);
                        g.FillRectangle(handle, p.X - 4, p.Y - 4, 8, 8);
                    }
            }
        }

        private int HitCorner(Point point, RectangleF r)
        {
            for (int i = 0; i < 4; i++)
            {
                var p = Corner(r, i);
                if (Math.Abs(point.X - p.X) <= 7 && Math.Abs(point.Y - p.Y) <= 7) return i;
            }
            return -1;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || view == null || Busy) return;
            Focus();
            var shape = Shape(EditingBody);
            corner = shape == null ? -1 : HitCorner(e.Location, BoundsOf(shape));
            if (corner < 0 && (shape == null || !BoundsOf(shape).Contains(e.Location)))
            {
                shape = Shape(!EditingBody);
                if (shape == null || !BoundsOf(shape).Contains(e.Location)) return;
                EditingBody = !EditingBody;
                SelectLayer(EditingBody);
            }
            initial = shape.Copy();
            draft = shape.Copy();
            anchor = e.Location;
            Capture = true;
            Invalidate();
        }

        private static int Clamp(int value, int min, int max) { return Math.Min(max, Math.Max(min, value)); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (draft == null)
            {
                var shape = view == null ? null : Shape(EditingBody);
                if (shape == null || Busy) { Cursor = Cursors.Default; return; }
                var rect = BoundsOf(shape);
                int hit = HitCorner(e.Location, rect);
                Cursor = hit == 0 || hit == 3 ? Cursors.SizeNWSE : hit >= 0 ? Cursors.SizeNESW :
                    rect.Contains(e.Location) ? Cursors.SizeAll : Cursors.Default;
                return;
            }
            int dx = (int)Math.Round((e.X - anchor.X) / scale) * Facing;
            int dy = (int)Math.Round((e.Y - anchor.Y) / scale);
            if (corner < 0)
            {
                draft.x = Clamp(initial.x + dx, -8192, 8192);
                draft.y = Clamp(initial.y + dy, -8192, 8192);
            }
            else
            {
                int horizontal = (corner % 2 == 0 ? -1 : 1) * Facing;
                int vertical = corner < 2 ? -1 : 1;
                draft.width = Clamp(initial.width + (int)Math.Round(horizontal * dx * .5), 0, 8192);
                draft.height = Clamp(initial.height + (int)Math.Round(vertical * dy * .5), 0, 8192);
                draft.x = Clamp(initial.x + horizontal * (draft.width - initial.width), -8192, 8192);
                draft.y = Clamp(initial.y + vertical * (draft.height - initial.height), -8192, 8192);
            }
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (draft == null || e.Button != MouseButtons.Left) return;
            var change = draft;
            bool moved = change.x != initial.x || change.y != initial.y || change.width != initial.width || change.height != initial.height;
            draft = null;
            Capture = false;
            if (moved) Commit(EditingBody, change);
            Invalidate();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && draft != null) { draft = null; Invalidate(); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && sprite != null) sprite.Dispose();
            base.Dispose(disposing);
        }
    }
}
