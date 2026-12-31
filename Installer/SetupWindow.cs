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
using Orbit;

static partial class Setup
{
    static readonly bool HighContrast = SystemInformation.HighContrast;
    static readonly Color Canvas = HighContrast ? SystemColors.Window : Color.FromArgb(20, 19, 32);
    static readonly Color Surface = HighContrast ? SystemColors.Window : Color.FromArgb(34, 32, 52);
    static readonly Color Field = HighContrast ? SystemColors.Window : Color.FromArgb(25, 24, 40);
    static readonly Color Edge = HighContrast ? SystemColors.WindowText : Color.FromArgb(88, 82, 116);
    static readonly Color Ink = HighContrast ? SystemColors.WindowText : Color.FromArgb(248, 246, 255);
    static readonly Color Muted = HighContrast ? SystemColors.WindowText : Color.FromArgb(187, 184, 210);
    static readonly Color Mint = HighContrast ? SystemColors.Highlight : Color.FromArgb(196, 174, 255);
    static readonly Color MintInk = HighContrast ? SystemColors.HighlightText : Color.FromArgb(34, 23, 55);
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
        readonly CheckBox webView;
        readonly Label webViewStatus;
        readonly SetupButton webViewHelp;
        readonly bool webViewMissing;
        bool webViewChosen;
        readonly ComponentCard full;
        readonly ComponentCard orbit;
        readonly ComponentCard transport;
        readonly TableLayoutPanel components;
        readonly TableLayoutPanel stack;
        readonly Panel content;
        readonly Panel footer;
        readonly HeaderArt header;
        readonly TextBox folder;
        readonly TextBox coordinator;
        readonly TableLayoutPanel coordinatorRow;
        bool OfferCoordinator
        {
            get
            {
#if LOCAL_CHAT_ONLY
                return false;
#else
                return !removing && !updating;
#endif
            }
        }
        readonly SetupButton browse;
        readonly SetupButton primary;
        readonly SetupButton secondary;
        readonly Meter progress;
        readonly TableLayoutPanel options;
        readonly ErrorProvider validation;
        bool busy;
        bool finished;
        InstallPaths completedPaths;

        internal SetupWindow(InstallPaths paths, bool removing, string edition = null)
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
            ClientSize = new Size(680, removing ? 375 : OfferCoordinator ? 646 : 576);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            BackColor = Canvas;
            ForeColor = Ink;
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            ShowIcon = Icon != null;
            validation = new ErrorProvider { ContainerControl = this, BlinkStyle = ErrorBlinkStyle.NeverBlink };

            header = new HeaderArt { Dock = DockStyle.Top, Height = 99 };
            var headerContent = new FlowLayoutPanel
            {
                Dock = DockStyle.Left, Width = 440, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                Padding = new Padding(23, 12, 0, 0), BackColor = Color.Transparent
            };
            heading = Copy(removing ? "Удаление Orbit" : updating ? "Обновление Orbit" : "Установка Orbit", Ink, 23F, true);
            heading.AutoSize = true;
            string current = updating ? AppVersion(paths.App) : "";
            string offered = removing ? current : PayloadVersion();
            version = Copy(updating && !removing && current.Length > 0 && current != offered
                ? current + "  →  " + offered : offered.Length == 0 ? "" : "Версия " + offered, Muted, 10.5F);
            version.AutoSize = true;
            version.Margin = new Padding(4, 2, 0, 0);
            headerContent.Controls.Add(heading);
            headerContent.Controls.Add(version);
            header.Controls.Add(headerContent);

            content = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(25, 14, 25, 0) };
            stack = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 6,
                GrowStyle = TableLayoutPanelGrowStyle.FixedSize
            };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, removing ? 48 : 30));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, removing ? 0 : 144));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, 72));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, removing ? 0 : 76));
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, 55));

            description = Copy(removing ? "Профиль, закрепления и настройки останутся доступны для переустановки."
                : updating ? "Выберите редакцию. Переписка, контакты и настройки сохранятся."
                : "Какой Orbit установить?", Ink, 11F, true);
            description.Dock = DockStyle.Fill;
            description.Margin = new Padding(0, 0, 0, 3);
            stack.Controls.Add(description, 0, 0);

            components = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 0, 0, 12),
                Visible = !removing, TabIndex = 0
            };
            for (int i = 0; i < 3; i++) components.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3F));
            components.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
#if LOCAL_CHAT_ONLY
            full = new ComponentCard(0, "Orbit Complete", "Launcher и Messenger\nс локальным чатом");
            transport = new ComponentCard(2, Messenger, "Локальные чаты и звонки\nбез дока и виджетов");
#else
            full = new ComponentCard(0, "Orbit Complete", "Launcher и Messenger\nс общими виджетами");
            transport = new ComponentCard(2, Messenger, "Чаты, звонки и VPN\nбез дока и виджетов");
#endif
            orbit = new ComponentCard(1, Launcher, "Док, виджеты и игры\nбез чатов и VPN");
            components.Controls.Add(full, 0, 0);
            components.Controls.Add(orbit, 1, 0);
            components.Controls.Add(transport, 2, 0);
            stack.Controls.Add(components, 0, 1);
            if (!removing)
            {
                string selection;
                try { selection = edition ?? ReadSelection(paths); }
                catch (InvalidDataException) { selection = "orbit"; }
                SelectComponents(selection);
            }

            var target = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = new Padding(0, 0, 0, 7), TabIndex = 1
            };
            target.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            target.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
            target.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            target.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            var folderTitle = Copy("Папка установки", Ink, 10F, true);
            folderTitle.Dock = DockStyle.Fill;
            target.Controls.Add(folderTitle, 0, 0);
            target.SetColumnSpan(folderTitle, 2);
            var folderField = new FolderPanel
            {
                Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(10, 9, 10, 4), Margin = new Padding(0, 2, 10, 0)
            };
            folder = new TextBox
            {
                Text = paths.Root, ReadOnly = updating || removing, BorderStyle = BorderStyle.None, Dock = DockStyle.Fill,
                BackColor = Surface, ForeColor = Ink, AccessibleName = "Папка установки", TabIndex = 0
            };
            folder.TextChanged += delegate
            {
                validation.SetError(folder, "");
                if (!busy && !finished) ShowStatus(SelectionHint, false);
            };
            folderField.Controls.Add(folder);
            target.Controls.Add(folderField, 0, 1);
            browse = new SetupButton(updating || removing ? "Открыть" : "Обзор…", false)
            { Dock = DockStyle.Fill, Margin = new Padding(0, 1, 0, 0), TabIndex = 1 };
            browse.Click += delegate { Browse(); };
            target.Controls.Add(browse, 1, 1);
            stack.Controls.Add(target, 0, 2);

            options = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = new Padding(0, 0, 0, 8),
                Visible = !removing, TabIndex = 2
            };
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            options.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            options.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            startup = Check("Запускать при входе в Windows", originalStartup);
            desktop = Check("Ярлыки на рабочем столе", !removing && !string.IsNullOrEmpty(paths.DesktopFolder)
                && (!updating || OwnDesktopShortcut(paths)));
            desktop.Enabled = !string.IsNullOrEmpty(paths.DesktopFolder);
            foreach (var card in new[] {full, orbit, transport})
                card.CheckedChanged += delegate { if (card.Checked) UpdateEdition(); };
            options.Controls.Add(startup, 0, 0);
            options.Controls.Add(desktop, 1, 0);
            string versionText = removing ? "" : WebViewRegistration.VersionText();
            webViewMissing = !removing && versionText.Length == 0;
            webView = Check("", false);
            webView.Click += delegate { webViewChosen = true; };
            webViewStatus = Copy("Microsoft Edge WebView2   ·   " + versionText + "   ·   Установлен", Mint, 9.5F);
            webViewStatus.Dock = DockStyle.Fill;
            Control runtimeInfo = webViewMissing ? (Control)webView : webViewStatus;
            options.Controls.Add(runtimeInfo, 0, 1);
            options.SetColumnSpan(runtimeInfo, 2);
            stack.Controls.Add(options, 0, 3);

            coordinatorRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top, ColumnCount = 2, RowCount = 2, Height = 68, Margin = new Padding(0),
                TabIndex = 3, Visible = OfferCoordinator && !orbit.Checked
            };
            coordinatorRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 48F));
            coordinatorRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 52F));
            coordinatorRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            coordinatorRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            var coordinatorTitle = Copy("Свой координатор · необязательно", Ink, 10F, true);
            coordinatorTitle.Dock = DockStyle.Fill;
            coordinatorRow.Controls.Add(coordinatorTitle, 0, 0);
            var certificateHint = Copy("HTTPS · нужен доверенный TLS-сертификат", Muted, 9.5F);
            certificateHint.Dock = DockStyle.Fill;
            certificateHint.TextAlign = ContentAlignment.TopRight;
            coordinatorRow.Controls.Add(certificateHint, 1, 0);
            var addressBox = new FolderPanel
            {
                Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(10, 9, 10, 4),
                Margin = new Padding(0, 2, 0, 2)
            };
            coordinator = new TextBox
            {
                BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, MaxLength = 2048,
                BackColor = Surface, ForeColor = Ink, AccessibleName = coordinatorTitle.Text,
                AccessibleDescription = "Домен или IP с портом. По умолчанию HTTPS. Можно указать позже в Orbit."
            };
            coordinator.HandleCreated += delegate
            {
                SendMessage(coordinator.Handle, 0x1501, IntPtr.Zero, "Домен или IP[:порт]   ·   Можно указать позже в Orbit");
            };
            coordinator.TextChanged += delegate
            {
                if (validation.GetError(coordinator).Length == 0) return;
                validation.SetError(coordinator, "");
                ShowStatus(SelectionHint, false);
            };
            addressBox.Controls.Add(coordinator);
            coordinatorRow.Controls.Add(addressBox, 0, 1);
            coordinatorRow.SetColumnSpan(addressBox, 2);
            stack.Controls.Add(coordinatorRow, 0, 4);

            var feedback = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = new Padding(0, 5, 0, 0)
            };
            feedback.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            feedback.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
            feedback.RowStyles.Add(new RowStyle(SizeType.Absolute, 10));
            feedback.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            progress = new Meter { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 1), Visible = false };
            feedback.Controls.Add(progress, 0, 0);
            feedback.SetColumnSpan(progress, 2);
            status = Copy(SelectionHint, Muted, 9.5F);
            status.Dock = DockStyle.Fill;
            status.Margin = new Padding(0, 5, 5, 0);
            feedback.Controls.Add(status, 0, 1);
            percent = Copy("", Mint, 9.5F, true);
            percent.Dock = DockStyle.Fill;
            percent.Margin = new Padding(0, 5, 0, 0);
            percent.TextAlign = ContentAlignment.TopRight;
            feedback.Controls.Add(percent, 1, 1);
            stack.Controls.Add(feedback, 0, 5);
            if (!removing) UpdateEdition();
            content.Controls.Add(stack);

            footer = new Panel { Dock = DockStyle.Bottom, Height = 72, BackColor = Surface, Padding = new Padding(19, 13, 25, 12) };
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
            webViewHelp = new SetupButton("Сайт Microsoft", false)
            { Size = new Size(148, 46), Margin = new Padding(0, 0, 9, 0), Visible = false, TabIndex = 2 };
            webViewHelp.Click += delegate
            {
                try { Process.Start(new ProcessStartInfo(WebViewDownload) { UseShellExecute = true }); }
                catch (Exception ex)
                {
                    if (!(ex is Win32Exception) && !IsPathError(ex)) throw;
                    ShowStatus("Откройте в браузере developer.microsoft.com/microsoft-edge/webview2", true);
                }
            };
            buttons.Controls.Add(webViewHelp);
            footer.Controls.Add(buttons);

            Controls.Add(content);
            Controls.Add(footer);
            Controls.Add(header);
            AcceptButton = primary;
            CancelButton = secondary;
            ActiveControl = removing ? secondary : primary;
            FormClosing += (sender, args) => { if (busy) args.Cancel = true; };
        }

        void SelectComponents(string selection)
        {
            if (selection == "transport") transport.Checked = true;
            else if (selection == "orbit") orbit.Checked = true;
            else full.Checked = true;
        }

        string SelectedComponents { get { return transport.Checked ? "transport" : orbit.Checked ? "orbit" : "all"; } }
        string SelectionHint
        {
            get
            {
                if (removing) return "";
                if (full.Checked) return "Два ярлыка и общий профиль. Звонки и чаты доступны в виджетах Orbit.";
                if (transport.Checked) return "Messenger открывается отдельно и оставляет меню «Пуск» и панель Windows на месте.";
                return "Launcher управляет рабочим столом. Messenger и VPN можно добавить позже.";
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr window, int message, IntPtr flag, string text);

        void UpdateEdition()
        {
            coordinatorRow.Visible = OfferCoordinator && !orbit.Checked;
            validation.SetError(coordinator, "");
            if (webViewMissing)
            {
                webView.Text = orbit.Checked
                    ? "Установить Microsoft Edge WebView2 для HTML-виджетов · нужен интернет"
                    : "Установить Microsoft Edge WebView2 для звонков · нужен интернет";
                if (!webViewChosen) webView.Checked = !orbit.Checked;
            }
            desktop.Text = full.Checked ? "Два ярлыка на рабочем столе" : "Ярлык на рабочем столе";
            if (!busy && !finished) ShowStatus(SelectionHint, false);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Rectangle work = Screen.FromControl(this).WorkingArea;
            if (Height > work.Height || Width > work.Width)
            {
                Size = new Size(Math.Min(Width, work.Width), Math.Min(Height, work.Height));
                if (StartPosition == FormStartPosition.CenterScreen) CenterToScreen();
            }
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
                try { ValidateDesktopShortcut(paths, SelectedComponents); }
                catch (InvalidOperationException ex) { ShowStatus(ex.Message, true); desktop.Focus(); return; }
            }

            string coordinatorOrigin = null;
            if (OfferCoordinator && !orbit.Checked && !paths.IsInstalled &&
                !TryCoordinator(coordinator.Text, out coordinatorOrigin))
            {
                const string hint = "Укажите домен или IP с портом без пути. HTTP разрешён только для 127.0.0.1 и [::1].";
                validation.SetError(coordinator, hint);
                ShowStatus(hint, true);
                coordinator.Focus();
                return;
            }
            bool coordinatorWarning = false;
            bool launchAtSignIn = startup.Checked;
            bool startDesktopShortcut = desktop.Checked;
            string selection = SelectedComponents;
            bool needWebView = webViewMissing && webView.Checked;
            string webViewWarning = null;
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
                            bool saveCoordinator = coordinatorOrigin != null && !paths.IsInstalled;
                            Install(paths, updates, selection);
                            Progress(updates, 95, "Сохраняем выбранные параметры");
                            if (launchAtSignIn != originalStartup) SetStartup(paths, launchAtSignIn);
                            else if (updating) MigrateStartup(paths);
                            SetDesktopShortcut(paths, startDesktopShortcut);
                            if (saveCoordinator)
                            {
                                try { SaveCoordinator(paths, coordinatorOrigin); }
                                catch (Exception ex)
                                {
                                    if (!IsPathError(ex)) throw;
                                    coordinatorWarning = true;
                                }
                            }
                        }
                    });
                    // Release the application mutex before any network work.
                    if (needWebView)
                    {
                        Progress(updates, 97, "Устанавливаем WebView2 с серверов Microsoft…");
                        webViewWarning = InstallWebView();
                    }
                });
            }
            catch (Exception ex) { failure = ex.Message; }
            busy = false;
            if (failure != null)
            {
                primary.Text = ActionTitle;
                primary.Enabled = secondary.Enabled = folder.Enabled = browse.Enabled = startup.Enabled = true;
                components.Enabled = coordinatorRow.Enabled = true;
                webView.Enabled = true;
                desktop.Enabled = !string.IsNullOrEmpty(paths.DesktopFolder);
                progress.Visible = false;
                percent.Text = "";
                ShowStatus(failure, true);
                return;
            }
            Finish(paths, webViewWarning);
            if (coordinatorWarning)
                MessageBox.Show(this, "Orbit установлен. Адрес координатора не сохранился. Его можно указать в настройках Orbit.",
                    "Свой координатор", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        void SetBusy()
        {
            primary.Text = removing ? "Удаление…" : updating ? "Обновление…" : "Установка…";
            primary.Enabled = secondary.Enabled = folder.Enabled = browse.Enabled = startup.Enabled = desktop.Enabled = false;
            components.Enabled = coordinatorRow.Enabled = false;
            webView.Enabled = false;
            validation.SetError(folder, "");
            ReportProgress(2, updating || removing ? "Готовим Orbit к завершению работы" : "Подготавливаем установку");
            content.ScrollControlIntoView(status);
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
            if (error) content.ScrollControlIntoView(status);
        }

        void Finish(InstallPaths paths, string webViewWarning = null)
        {
            finished = true;
            completedPaths = paths;
            heading.Text = removing ? "Orbit удалён" : EditionName(SelectedComponents) + " готов";
            description.Text = removing ? "Настройки и закрепления сохранены для переустановки."
                : transport.Checked ? "Откройте Messenger сейчас или запустите позже из меню «Пуск»."
                : orbit.Checked ? "Orbit Launcher установлен без чатов и VPN."
                : "Launcher и Messenger теперь доступны в меню «Пуск».";
            folder.Text = paths.Root;
            folder.ReadOnly = true;
            folder.Enabled = !removing;
            browse.Text = "Открыть";
            browse.Enabled = !removing;
            options.Visible = false;
            components.Visible = coordinatorRow.Visible = false;
            stack.RowStyles[1].Height = stack.RowStyles[3].Height = 0;
            if (!removing)
            {
                int oldHeight = Height;
                stack.PerformLayout();
                ClientSize = new Size(ClientSize.Width, Math.Min(ClientSize.Height, header.Height + footer.Height +
                    stack.Height + content.Padding.Vertical + 12));
                Top += (oldHeight - Height) / 2;
            }
            primary.Text = removing ? "Готово" : transport.Checked ? "Открыть Messenger" : "Открыть Orbit";
            primary.Danger = false;
            primary.Enabled = true;
            secondary.Text = "Закрыть";
            secondary.Enabled = true;
            ReportProgress(100, removing ? "Удаление завершено." : webViewWarning == "" ?
                "Установка завершена. WebView2 готов." : "Установка завершена.");
            if (!removing && webViewMissing && webViewWarning != "" && (!orbit.Checked || webViewWarning != null))
            {
                webViewHelp.Visible = true;
                string missing = orbit.Checked ? "Для HTML-виджетов нужен WebView2." : "Для звонков нужен WebView2.";
                ShowStatus((webViewWarning ?? "WebView2 пропущен.") + " " + missing, webViewWarning != null);
            }
            primary.Focus();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) validation.Dispose();
            base.Dispose(disposing);
        }

#if TEST_PATHS
        internal int TestSelection(string expected, string choice)
        {
            if (!IsSelection(choice) || SelectedComponents != expected) return 2;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-2600, -2600);
            ShowInTaskbar = false;
            int result = 3;
            Shown += async delegate
            {
                var button = choice == "all" ? full : choice == "transport" ? transport : orbit;
                button.PerformClick();
                coordinator.Text = Environment.GetEnvironmentVariable("ORBIT_SETUP_TEST_COORDINATOR") ?? "";
                if (!button.Checked || SelectedComponents != choice ||
                    (full.Checked ? 1 : 0) + (orbit.Checked ? 1 : 0) + (transport.Checked ? 1 : 0) != 1)
                {
                    Close();
                    return;
                }
                await PerformAction();
                result = finished && ReadSelection(completedPaths) == choice ? 0 : 4;
                Close();
            };
            Application.Run(this);
            return result;
        }

        internal void SavePreview(string path)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-2600, -2600);
            ShowInTaskbar = false;
            Show();
            string state = Environment.GetEnvironmentVariable("ORBIT_SETUP_TEST_SCREEN");
            string selection = Environment.GetEnvironmentVariable("ORBIT_SETUP_TEST_COMPONENTS");
            if (!removing && IsSelection(selection)) SelectComponents(selection);
            if (state == "success") Finish(original);
            else if (state == "webview-failed") Finish(original, "Нет подключения к Microsoft.");
            else if (state == "progress") { busy = true; SetBusy(); ReportProgress(64, "Копируем файлы Orbit"); }
            string samplePath = Environment.GetEnvironmentVariable("ORBIT_SETUP_TEST_PREVIEW_PATH");
            if (!string.IsNullOrEmpty(samplePath)) folder.Text = samplePath;
            if (state == "error") ShowStatus("В папке уже есть файлы. Выберите пустую папку или укажите новую.", true);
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

    static void PaintSurface(Graphics g, Rectangle area, int radius)
    {
        g.Clear(Canvas);
        if (area.Width < 4 || area.Height < 4) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var shape = Rounded(Rectangle.Inflate(area,-1,-1), (int)(radius*g.DpiX/96F)))
        using (var fill = new SolidBrush(Surface))
        using (var border = new Pen(HighContrast ? Edge : Color.FromArgb(46,45,68)))
        {
            g.FillPath(fill,shape);
            g.DrawPath(border,shape);
        }
    }

    sealed class FolderPanel : Panel
    {
        protected override void OnPaintBackground(PaintEventArgs e) { PaintSurface(e.Graphics, ClientRectangle, 10); }
    }

    sealed class HeaderArt : Panel
    {
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (ClientSize.Width < 1 || ClientSize.Height < 1) return;
            Graphics g = e.Graphics;
            if (HighContrast) { g.Clear(Canvas); return; }
            using (var background = new LinearGradientBrush(ClientRectangle, Color.FromArgb(31, 29, 49),
                Color.FromArgb(56, 46, 90), LinearGradientMode.Horizontal))
                g.FillRectangle(background, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var state = g.Save();
            float unit = Height / 100F;
            g.TranslateTransform(Width - 118 * unit, Height / 2F);
            g.ScaleTransform(unit, unit);
            var stars = new Random(9);
            for (int i = 0; i < 45; i++)
            {
                float radius = i % 4 == 0 ? 1.8F : 1F;
                using (var light = new SolidBrush(Color.FromArgb(stars.Next(45,180), Ink)))
                    g.FillEllipse(light, stars.Next(-200, 118), stars.Next(-50, 50), radius, radius);
            }
            using (var halo = new GraphicsPath())
            {
                halo.AddEllipse(-125,-100,250,200);
                using (var glow = new PathGradientBrush(halo))
                {
                    glow.CenterColor = Color.FromArgb(140,153,119,255);
                    glow.SurroundColors = new [] { Color.Transparent };
                    g.FillPath(glow,halo);
                }
            }
            using (var outer = new Pen(Color.FromArgb(95, 209, 195, 255), 1F))
            using (var inner = new Pen(Color.FromArgb(190, 218, 210, 255), 1.35F))
            {
                g.RotateTransform(-20);
                g.DrawEllipse(outer, -108, -26, 216, 52);
                g.DrawEllipse(inner, -79, -19, 158, 38);
                using (var ball = new SolidBrush(Ink)) g.FillEllipse(ball, 74, -5, 10, 10);
                using (var ball = new SolidBrush(Mint)) g.FillEllipse(ball, -102, -12, 6, 6);
                using (var sphere = new GraphicsPath())
                {
                    sphere.AddEllipse(-31,-31,62,62);
                    using (var orb = new PathGradientBrush(sphere))
                    {
                        orb.CenterPoint = new PointF(-11,-17);
                        orb.CenterColor = Color.FromArgb(251,243,255);
                        orb.SurroundColors = new [] { Color.FromArgb(103,64,178) };
                        g.FillPath(orb,sphere);
                    }
                    g.DrawPath(outer,sphere);
                }
                g.DrawArc(inner, -79, -19, 158, 38, 0, 180);
            }
            g.Restore(state);
        }
    }

    // Keep RadioButton semantics so keyboard navigation and screen readers
    // follow the same mutually exclusive selection as mouse users.
    sealed class ComponentCard : RadioButton
    {
        readonly string detail;
        readonly Font titleFont;
        readonly Font detailFont;
        bool hover;

        internal ComponentCard(int index, string title, string detail)
        {
            this.detail = detail;
            TabIndex = index;
            AccessibleName = Text = title;
            AccessibleDescription = detail.Replace("\n"," ");
            titleFont = new Font("Segoe UI", 10.5F, FontStyle.Bold);
            detailFont = new Font("Segoe UI", 9.5F);
            Dock = DockStyle.Fill;
            Margin = new Padding(index * 3, 0, (2 - index) * 3, 0);
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }
        protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Canvas);
            if (Width < 16 || Height < 16) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = g.DpiX / 96F;
            bool active = Enabled && (hover || Focused && ShowFocusCues);
            Color accent = Checked || active ? Mint : Muted;
            Color fill = HighContrast ? Surface : Checked ? Color.FromArgb(60, 49, 88)
                : active ? Color.FromArgb(44, 41, 66) : Surface;
            using (var area = Rounded(Rectangle.Inflate(ClientRectangle, -2,-2), (int)(15*scale)))
            using (var face = new LinearGradientBrush(ClientRectangle,fill,
                !HighContrast && Checked ? Color.FromArgb(44,39,67) : fill, 60F))
            using (var edge = new Pen(Checked || active ? Mint : Edge, scale * (Checked ? 1.5F : 1F)))
            {
                g.FillPath(face,area);
                g.DrawPath(edge,area);
            }
            var state = g.Save();
            g.ScaleTransform(scale, scale);
            float mark = Width / scale - 23;
            using (var pen = new Pen(accent, 1.65F))
            using (var dot = new SolidBrush(accent))
            {
                g.DrawEllipse(pen, mark-7, 16, 14, 14);
                if (Checked) g.FillEllipse(dot, mark-4, 19, 8, 8);
                if (!HighContrast)
                {
                    if (TabIndex == 0)
                    {
                        var layer = g.Save();
                        g.TranslateTransform(14,11);
                        g.ScaleTransform(.24F,.24F);
                        EditionIcons.Paint(g,false,false);
                        g.Restore(layer);
                    }
                    g.TranslateTransform(TabIndex == 0 ? 37 : 14,11);
                    g.ScaleTransform(.24F,.24F);
                    EditionIcons.Paint(g,TabIndex != 1,false);
                }
                else if (TabIndex == 2)
                {
                    using (var balloon = Rounded(new Rectangle(15,13,26,18),7)) g.DrawPath(pen,balloon);
                    g.DrawLine(pen,22,31,20,36);
                    g.DrawLine(pen,20,36,29,31);
                    for (int x=21;x<=33;x+=6) g.FillEllipse(dot,x-1,21,2.4F,2.4F);
                }
                else if (TabIndex == 1)
                {
                    using (var screen = Rounded(new Rectangle(16, 14, 23, 16), 3)) g.DrawPath(pen,screen);
                    g.DrawLine(pen,22,34,33,34);
                    g.DrawLine(pen,23,26,32,26);
                }
                else
                {
                    g.TranslateTransform(28,24);
                    g.RotateTransform(-28);
                    g.DrawEllipse(pen,-13,-5,26,10);
                    g.DrawEllipse(pen,-8,-8,16,16);
                    g.FillEllipse(dot,10,-2.5F,5,5);
                }
            }
            g.Restore(state);
            int pad = (int)Math.Round(14*scale);
            int y = (int)Math.Round(46*scale);
            int h = (int)Math.Round(24*scale);
            var flags = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g,Text,titleFont,new Rectangle(pad,y,Width-2*pad,h),Enabled ? Ink : Muted,flags);
            TextRenderer.DrawText(g,detail,detailFont,new Rectangle(pad,y+h,Width-2*pad,Height-y-h-4),Muted,flags);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-8,-8),Ink,fill);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); detailFont.Dispose(); }
            base.Dispose(disposing);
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
                else fill = emphasized ? (pressed ? Color.FromArgb(166, 143, 226) : Color.FromArgb(217, 204, 255))
                                       : Color.FromArgb(58, 52, 83);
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
