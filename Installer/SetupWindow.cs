using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

static partial class Setup
{
    static readonly bool HighContrast = SystemInformation.HighContrast;
    static readonly Color Canvas = HighContrast ? SystemColors.Window : Color.FromArgb(17, 24, 37);
    static readonly Color Surface = HighContrast ? SystemColors.Window : Color.FromArgb(25, 36, 54);
    static readonly Color Field = HighContrast ? SystemColors.Window : Color.FromArgb(13, 21, 33);
    static readonly Color Edge = HighContrast ? SystemColors.WindowText : Color.FromArgb(52, 70, 91);
    static readonly Color Ink = HighContrast ? SystemColors.WindowText : Color.FromArgb(242, 247, 252);
    static readonly Color Muted = HighContrast ? SystemColors.WindowText : Color.FromArgb(170, 190, 207);
    static readonly Color Mint = HighContrast ? SystemColors.Highlight : Color.FromArgb(184, 244, 214);
    static readonly Color MintInk = HighContrast ? SystemColors.HighlightText : Color.FromArgb(15, 42, 37);
    static readonly Color ErrorInk = HighContrast ? SystemColors.WindowText : Color.FromArgb(255, 174, 178);

    sealed class SetupWindow : Form
    {
        readonly InstallPaths original;
        readonly bool removing;
        readonly bool updating;
        readonly bool originalStartup;
        readonly Label heading;
        readonly Label version;
        readonly Label description;
        readonly Label status;
        readonly Label percent;
        readonly CheckBox startup;
        readonly CheckBox desktop;
        readonly TextBox folder;
        readonly SetupButton browse;
        readonly SetupButton primary;
        readonly SetupButton secondary;
        readonly Meter progress;
        readonly TableLayoutPanel options;
        readonly ErrorProvider validation;
        bool busy;
        bool finished;
        InstallPaths completedPaths;

        internal SetupWindow(InstallPaths paths, bool removing)
        {
            original = paths;
            this.removing = removing;
            updating = paths.IsInstalled;
            originalStartup = !removing && updating && StartsAtLogin(paths);
            Text = removing ? "Удаление Orbit" : "Установщик Orbit";
            Font = new Font("Segoe UI", 10F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(620, removing ? 407 : 478);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            BackColor = Canvas;
            ForeColor = Ink;
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            ShowIcon = Icon != null;
            validation = new ErrorProvider { ContainerControl = this, BlinkStyle = ErrorBlinkStyle.NeverBlink };

            var header = new HeaderArt { Dock = DockStyle.Top, Height = 128 };
            var headerContent = new FlowLayoutPanel
            {
                Dock = DockStyle.Left, Width = 440, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                Padding = new Padding(25, 22, 0, 0), BackColor = Color.Transparent
            };
            heading = Copy(removing ? "Удаление Orbit" : updating ? "Обновление Orbit" : "Установка Orbit", Ink, 23F, true);
            heading.AutoSize = true;
            string current = updating ? AppVersion(paths.App) : "";
            string offered = removing ? current : PayloadVersion();
            version = Copy(updating && !removing && current.Length > 0 && current != offered
                ? current + "  →  " + offered : offered.Length == 0 ? "" : "Версия " + offered, Muted, 10.5F);
            version.AutoSize = true;
            version.Margin = new Padding(4, 6, 0, 0);
            headerContent.Controls.Add(heading);
            headerContent.Controls.Add(version);
            header.Controls.Add(headerContent);

            var content = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(25, 17, 25, 0) };
            var stack = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 4,
                GrowStyle = TableLayoutPanelGrowStyle.FixedSize
            };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, 79));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, removing ? 0 : 73));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));

            description = Copy(removing ? "Профиль, закрепления и настройки останутся доступны для переустановки."
                : updating ? "Orbit обновится в текущей папке. Настройки и закрепления сохранятся."
                : "Установка для вашей учётной записи. Ярлык появится в меню «Пуск».", Muted, 10.5F);
            description.Dock = DockStyle.Fill;
            description.Margin = new Padding(0, 0, 0, 3);
            stack.Controls.Add(description, 0, 0);

            var target = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = new Padding(0, 0, 0, 10),
                Padding = new Padding(12, 7, 10, 7), BackColor = Surface
            };
            target.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            target.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
            target.RowStyles.Add(new RowStyle(SizeType.Absolute, 19));
            target.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            var folderTitle = Copy("Папка установки", Ink, 9.5F, true);
            folderTitle.Dock = DockStyle.Fill;
            target.Controls.Add(folderTitle, 0, 0);
            target.SetColumnSpan(folderTitle, 2);
            var folderField = new Panel
            {
                Dock = DockStyle.Fill, BackColor = Field, Padding = new Padding(8, 6, 8, 4), Margin = new Padding(0, 2, 10, 0)
            };
            folder = new TextBox
            {
                Text = paths.Root, ReadOnly = updating || removing, BorderStyle = BorderStyle.None, Dock = DockStyle.Fill,
                BackColor = Field, ForeColor = Ink, AccessibleName = "Папка установки", TabIndex = 0
            };
            folder.TextChanged += delegate
            {
                validation.SetError(folder, "");
                if (!busy && !finished) ShowStatus("", false);
            };
            folderField.Controls.Add(folder);
            target.Controls.Add(folderField, 0, 1);
            browse = new SetupButton(updating || removing ? "Открыть" : "Обзор…", false)
            { Dock = DockStyle.Fill, Margin = new Padding(0, 1, 0, 0), TabIndex = 1 };
            browse.Click += delegate { Browse(); };
            target.Controls.Add(browse, 1, 1);
            stack.Controls.Add(target, 0, 1);

            options = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 0, 0, 8),
                Padding = new Padding(10, 4, 10, 4), BackColor = Surface, Visible = !removing
            };
            options.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            options.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            startup = Check("Запускать при входе в Windows", originalStartup);
            desktop = Check("Создать ярлык на рабочем столе", !removing && updating && OwnDesktopShortcut(paths));
            desktop.Enabled = !string.IsNullOrEmpty(paths.DesktopFolder);
            options.Controls.Add(startup, 0, 0);
            options.Controls.Add(desktop, 0, 1);
            stack.Controls.Add(options, 0, 2);

            var feedback = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = new Padding(0)
            };
            feedback.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            feedback.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
            feedback.RowStyles.Add(new RowStyle(SizeType.Absolute, 10));
            feedback.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            progress = new Meter { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 1), Visible = false };
            feedback.Controls.Add(progress, 0, 0);
            feedback.SetColumnSpan(progress, 2);
            status = Copy("", Muted, 10F);
            status.Dock = DockStyle.Fill;
            status.Margin = new Padding(0, 5, 5, 0);
            feedback.Controls.Add(status, 0, 1);
            percent = Copy("", Mint, 9.5F, true);
            percent.Dock = DockStyle.Fill;
            percent.Margin = new Padding(0, 5, 0, 0);
            percent.TextAlign = ContentAlignment.TopRight;
            feedback.Controls.Add(percent, 1, 1);
            stack.Controls.Add(feedback, 0, 3);
            content.Controls.Add(stack);

            var footer = new Panel { Dock = DockStyle.Bottom, Height = 72, BackColor = Surface, Padding = new Padding(19, 13, 25, 12) };
            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false
            };
            primary = new SetupButton(ActionTitle, true, removing)
            { Size = new Size(162, 46), Margin = new Padding(0, 0, 0, 0), TabIndex = 0 };
            secondary = new SetupButton("Отмена", false) { Size = new Size(100, 46), Margin = new Padding(0, 0, 9, 0), TabIndex = 1 };
            primary.Click += async delegate { await PerformAction(); };
            secondary.Click += delegate { Close(); };
            buttons.Controls.Add(primary);
            buttons.Controls.Add(secondary);
            footer.Controls.Add(buttons);

            Controls.Add(content);
            Controls.Add(footer);
            Controls.Add(header);
            AcceptButton = primary;
            CancelButton = secondary;
            ActiveControl = removing ? secondary : primary;
            FormClosing += (sender, args) => { if (busy) args.Cancel = true; };
        }

        string ActionTitle { get { return removing ? "Удалить" : updating ? "Обновить" : "Установить"; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (HighContrast) return;
            int value = 1;
            try
            {
                if (DwmSetWindowAttribute(Handle, 20, ref value, sizeof(int)) != 0)
                    DwmSetWindowAttribute(Handle, 19, ref value, sizeof(int));
            }
            catch (Exception ex)
            {
                if (!(ex is DllNotFoundException) && !(ex is EntryPointNotFoundException)) throw;
            }
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

        static Label Copy(string text, Color color, float size, bool bold = false)
        {
            return new Label
            {
                Text = text, AutoSize = false, Margin = new Padding(0), UseMnemonic = false, ForeColor = color,
                Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular),
                BackColor = Color.Transparent
            };
        }

        static CheckBox Check(string text, bool selected)
        {
            return new SetupOption { Text = text, UseMnemonic = false, Checked = selected, Dock = DockStyle.Fill,
                ForeColor = Ink, Margin = new Padding(0) };
        }

        void Browse()
        {
            if (busy) return;
            try
            {
                if (folder.ReadOnly)
                {
                    if (Directory.Exists(folder.Text))
                        using (Process.Start(new ProcessStartInfo(folder.Text) { UseShellExecute = true })) { }
                    else ShowStatus("Папка пока недоступна.", true);
                    return;
                }
                using (var dialog = new FolderBrowserDialog
                {
                    Description = "Выберите папку для установки Orbit",
                    SelectedPath = Directory.Exists(folder.Text) ? folder.Text : Path.GetDirectoryName(original.DefaultRoot),
                    ShowNewFolderButton = true
                })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    string chosen = dialog.SelectedPath;
                    folder.Text = Directory.GetFileSystemEntries(chosen).Length == 0 ||
                        "Orbit".Equals(Path.GetFileName(chosen.TrimEnd('\\')), StringComparison.OrdinalIgnoreCase)
                        ? chosen : Path.Combine(chosen, "Orbit");
                }
            }
            catch (Exception ex)
            {
                if (!IsPathError(ex) && !(ex is Win32Exception)) throw;
                ShowStatus(ex.Message, true);
            }
        }

        async Task PerformAction()
        {
            if (busy) return;
            if (finished)
            {
                if (removing) { Close(); return; }
                try { LaunchOrbit(completedPaths); Close(); }
                catch (Exception ex)
                {
                    if (!(ex is Win32Exception) && !IsPathError(ex)) throw;
                    ShowStatus("Orbit установлен. Его также можно открыть из меню «Пуск». " + ex.Message, true);
                }
                return;
            }

            InstallPaths paths;
            try
            {
                paths = folder.ReadOnly ? original : original.At(folder.Text);
                if (!removing) ValidateTarget(paths);
            }
            catch (Exception ex)
            {
                if (!IsPathError(ex)) throw;
                ShowStatus(ex.Message, true);
                if (!folder.ReadOnly)
                {
                    validation.SetError(folder, ex.Message);
                    folder.Focus();
                }
                return;
            }

            if (!removing && desktop.Checked)
            {
                try { ValidateDesktopShortcut(paths); }
                catch (InvalidOperationException ex) { ShowStatus(ex.Message, true); desktop.Focus(); return; }
            }

            bool launchAtSignIn = startup.Checked;
            bool startDesktopShortcut = desktop.Checked;
            busy = true;
            SetBusy();
            var updates = new Progress<SetupProgress>(item =>
            {
                if (busy && !IsDisposed) ReportProgress(item.Percent, item.Caption);
            });
            string failure = null;
            try
            {
                await Task.Run(delegate
                {
                    Maintain(paths, delegate
                    {
                        if (removing) Remove(paths, updates);
                        else
                        {
                            Install(paths, updates);
                            Progress(updates, 95, "Сохраняем выбранные параметры");
                            if (launchAtSignIn != originalStartup) SetStartup(paths, launchAtSignIn);
                            else if (updating) MigrateStartup(paths);
                            SetDesktopShortcut(paths, startDesktopShortcut);
                        }
                    });
                });
            }
            catch (Exception ex) { failure = ex.Message; }
            busy = false;
            if (failure != null)
            {
                primary.Text = ActionTitle;
                primary.Enabled = secondary.Enabled = folder.Enabled = browse.Enabled = startup.Enabled = true;
                desktop.Enabled = !string.IsNullOrEmpty(paths.DesktopFolder);
                progress.Visible = false;
                percent.Text = "";
                ShowStatus(failure, true);
                return;
            }
            Finish(paths);
        }

        void SetBusy()
        {
            primary.Text = removing ? "Удаление…" : updating ? "Обновление…" : "Установка…";
            primary.Enabled = secondary.Enabled = folder.Enabled = browse.Enabled = startup.Enabled = desktop.Enabled = false;
            validation.SetError(folder, "");
            ReportProgress(2, updating || removing ? "Готовим Orbit к завершению работы" : "Подготавливаем установку");
        }

        void ReportProgress(int value, string caption)
        {
            progress.Visible = true;
            progress.Value = value;
            percent.Text = value + " %";
            ShowStatus(caption, false);
        }

        void ShowStatus(string message, bool error)
        {
            status.ForeColor = error ? ErrorInk : Muted;
            status.Text = message;
        }

        void Finish(InstallPaths paths)
        {
            finished = true;
            completedPaths = paths;
            heading.Text = removing ? "Orbit удалён" : "Orbit готов";
            description.Text = removing ? "Настройки и закрепления сохранены для переустановки."
                : "Orbit можно запустить сейчас или позже из меню «Пуск».";
            folder.Text = paths.Root;
            folder.ReadOnly = true;
            folder.Enabled = !removing;
            browse.Text = "Открыть";
            browse.Enabled = !removing;
            options.Visible = false;
            primary.Text = removing ? "Готово" : "Открыть Orbit";
            primary.Danger = false;
            primary.Enabled = true;
            secondary.Text = "Закрыть";
            secondary.Enabled = true;
            ReportProgress(100, removing ? "Удаление завершено." : "Установка завершена.");
            primary.Focus();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) validation.Dispose();
            base.Dispose(disposing);
        }

#if TEST_PATHS
        internal void SavePreview(string path)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-2600, -2600);
            ShowInTaskbar = false;
            Show();
            string state = Environment.GetEnvironmentVariable("ORBIT_SETUP_TEST_SCREEN");
            if (state == "success") Finish(original);
            else if (state == "progress") { busy = true; SetBusy(); ReportProgress(64, "Копируем файлы Orbit"); }
            else if (state == "error") ShowStatus("В папке уже есть файлы. Выберите пустую папку или укажите новую.", true);
            string samplePath = Environment.GetEnvironmentVariable("ORBIT_SETUP_TEST_PREVIEW_PATH");
            if (!string.IsNullOrEmpty(samplePath)) folder.Text = samplePath;
            Application.DoEvents();
            using (var bitmap = new Bitmap(Width, Height))
            {
                DrawToBitmap(bitmap, new Rectangle(0, 0, Width, Height));
                bitmap.Save(path, ImageFormat.Png);
            }
            busy = false;
            Close();
        }
#endif
    }

    sealed class HeaderArt : Panel
    {
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (ClientSize.Width < 1 || ClientSize.Height < 1) return;
            Graphics g = e.Graphics;
            if (HighContrast) { g.Clear(Canvas); return; }
            using (var background = new LinearGradientBrush(ClientRectangle, Color.FromArgb(25, 33, 54),
                Color.FromArgb(21, 51, 56), LinearGradientMode.Horizontal))
                g.FillRectangle(background, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var state = g.Save();
            float unit = Height / 128F;
            g.TranslateTransform(Width - 86 * unit, Height / 2F);
            g.ScaleTransform(unit, unit);
            using (var outer = new Pen(Color.FromArgb(110, 150, 221, 193), 1.15F))
            using (var inner = new Pen(Color.FromArgb(175, 184, 244, 214), 1.5F))
            {
                g.RotateTransform(-29);
                g.DrawEllipse(outer, -70, -33, 140, 66);
                g.DrawEllipse(inner, -54, -23, 108, 46);
                using (var ball = new SolidBrush(Mint)) g.FillEllipse(ball, 48, -5, 10, 10);
                g.RotateTransform(29);
                using (var orb = new LinearGradientBrush(new Rectangle(-19, -19, 38, 38),
                    Color.FromArgb(202, 244, 230), Color.FromArgb(80, 146, 133), 55F))
                    g.FillEllipse(orb, -19, -19, 38, 38);
            }
            g.Restore(state);
        }
    }

    sealed class SetupButton : Button
    {
        readonly bool emphasized;
        bool hovered;
        bool pressed;
        internal bool Danger { get; set; }

        internal SetupButton(string text, bool emphasized, bool danger = false)
        {
            Text = text;
            this.emphasized = emphasized;
            Danger = danger;
            Font = new Font("Segoe UI", 10.5F, emphasized ? FontStyle.Bold : FontStyle.Regular);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            UseMnemonic = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = e.Button == MouseButtons.Left; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Canvas);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle area = Rectangle.Inflate(ClientRectangle, -1, -1);
            if (area.Width < 2 || area.Height < 2) return;
            bool danger = Danger && !HighContrast;
            Color fill = !Enabled ? Surface : emphasized ? (danger ? Color.FromArgb(250, 178, 181) : Mint) : Field;
            if (Enabled && !HighContrast && (pressed || hovered))
            {
                if (danger) fill = pressed ? Color.FromArgb(224, 144, 151) : Color.FromArgb(255, 202, 202);
                else fill = emphasized ? (pressed ? Color.FromArgb(139, 214, 180) : Color.FromArgb(208, 251, 230))
                                       : Color.FromArgb(39, 61, 77);
            }
            using (var shape = Rounded(area, Math.Min(area.Height / 2, Math.Max(5, (int)Math.Round(e.Graphics.DpiX / 10F)))))
            using (var face = new SolidBrush(fill))
            using (var border = new Pen(Focused && Enabled ? Mint : Edge))
            {
                g.FillPath(face, shape);
                if (!emphasized || Focused || !Enabled) g.DrawPath(border, shape);
            }
            Color text = !Enabled ? Muted : emphasized ? (danger ? Color.FromArgb(58, 18, 30) : MintInk) : Ink;
            TextRenderer.DrawText(g, Text, Font, area, text, TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues)
            {
                Rectangle focus = Rectangle.Inflate(area, -5, -4);
                if (focus.Width > 0 && focus.Height > 0) ControlPaint.DrawFocusRectangle(g, focus, text, fill);
            }
        }
    }

    sealed class SetupOption : CheckBox
    {
        internal SetupOption()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int side = Math.Max(12, (int)Math.Round(g.DpiX / 6F));
            var mark = new Rectangle(2, (Height - side) / 2, side, side);
            using (var shape = Rounded(mark, Math.Max(3, side / 4)))
            using (var fill = new SolidBrush(Checked && Enabled ? Mint : Field))
            using (var stroke = new Pen(Checked && Enabled ? Mint : Edge))
            {
                g.FillPath(fill, shape);
                g.DrawPath(stroke, shape);
            }
            if (Checked)
            {
                using (var check = new Pen(Enabled ? MintInk : Muted, Math.Max(1F, g.DpiX / 50F)))
                {
                    check.StartCap = check.EndCap = LineCap.Round;
                    g.DrawLines(check, new PointF[]
                    {
                        new PointF(mark.X + side * .24F, mark.Y + side * .52F),
                        new PointF(mark.X + side * .43F, mark.Y + side * .70F),
                        new PointF(mark.X + side * .77F, mark.Y + side * .32F)
                    });
                }
            }

            var label = new Rectangle(mark.Right + side / 2, 0, Math.Max(0, Width - mark.Right - side), Height);
            Color text = Enabled ? Ink : Muted;
            TextRenderer.DrawText(g, Text, Font, label, text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues && label.Width > 4)
                ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(label, 0, -3), text, Surface);
        }
    }

    sealed class Meter : Control
    {
        int value;
        public int Value
        {
            get { return value; }
            set { this.value = Math.Min(100, Math.Max(0, value)); Invalidate(); }
        }

        internal Meter()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            AccessibleName = "Ход установки";
            AccessibleRole = AccessibleRole.ProgressBar;
            TabStop = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Canvas);
            Rectangle track = Rectangle.Inflate(ClientRectangle, 0, -2);
            if (track.Width < 2 || track.Height < 2) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = Rounded(track, track.Height / 2))
            using (var background = new SolidBrush(Edge))
            {
                e.Graphics.FillPath(background, shape);
                if (value == 0) return;
                using (var fill = new SolidBrush(Mint))
                {
                    Rectangle part = new Rectangle(track.X, track.Y, Math.Max(1, track.Width * value / 100), track.Height);
                    e.Graphics.SetClip(shape);
                    e.Graphics.FillRectangle(fill, part);
                    e.Graphics.ResetClip();
                }
            }
        }
    }

    static GraphicsPath Rounded(Rectangle area, int radius)
    {
        int side = Math.Min(Math.Min(area.Width, area.Height), Math.Max(1, radius * 2));
        var path = new GraphicsPath();
        path.AddArc(area.Left, area.Top, side, side, 180, 90);
        path.AddArc(area.Right - side, area.Top, side, side, 270, 90);
        path.AddArc(area.Right - side, area.Bottom - side, side, side, 0, 90);
        path.AddArc(area.Left, area.Bottom - side, side, side, 90, 90);
        path.CloseFigure();
        return path;
    }

    static string PayloadVersion()
    {
        using (var file = Assembly.GetExecutingAssembly().GetManifestResourceStream("Orbit.Version.txt"))
        {
            if (file == null) return "";
            using (var reader = new StreamReader(file)) return FriendlyVersion(reader.ReadToEnd());
        }
    }

    static string AppVersion(string app)
    {
        return File.Exists(app) ? FriendlyVersion(FileVersionInfo.GetVersionInfo(app).ProductVersion) : "";
    }

    static string FriendlyVersion(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return value.Trim().Split('+')[0];
    }
}
