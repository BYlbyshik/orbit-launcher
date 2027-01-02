using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    FrameworkElement DiagnosticsCard()
    {
        var journal = OrbitDiagnostics.Current;
        var card = Panel(OrbitGlass.Surface(), 16, new Thickness(15, 13, 15, 12), OrbitGlass.Rim());
        card.Margin = new Thickness(0, 0, 5, 6);
        var stack = new StackPanel();
        card.Child = stack;
        var header = new DockPanel();
        var toggle = Button(null, null, padding: new Thickness(11, 6, 11, 6));
        DockPanel.SetDock(toggle, Dock.Right);
        header.Children.Add(toggle);
        var title = Label("Диагностика", 14, Text, true);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        stack.Children.Add(header);
        var info = Label("Повторите сбой и сохраните ZIP. В нём будут время, действия в Orbit, этапы подключения и ошибки. Без переписки, адресов, имён и кодов. Отправляете файл только вы.", 12, Muted);
        info.TextWrapping = TextWrapping.Wrap;
        info.Margin = new Thickness(0,7,0,10);
        stack.Children.Add(info);
        var row = new WrapPanel();
        var export = Button(Label("Собрать логи",12,Dark,true),null,Accent,new Thickness(13,8,13,8));
        var clear = Button(Label("Очистить",12,Text,true),null,OrbitGlass.Surface(true),new Thickness(13,8,13,8));
        export.Margin = new Thickness(0,0,8,5);
        clear.Margin = new Thickness(0,0,0,5);
        row.Children.Add(export);
        row.Children.Add(clear);
        stack.Children.Add(row);
        var status = Label("",11.5,Muted);
        status.TextWrapping = TextWrapping.Wrap;
        status.Margin = new Thickness(0,3,0,0);
        stack.Children.Add(status);

        void Refresh(string? message = null)
        {
            bool on = journal?.Enabled == true;
            toggle.Content = Label(on ? "Включено" : "Выключено",11.5,on ? Dark : Text,true);
            toggle.Background = on ? Accent : OrbitGlass.Surface(true);
            toggle.ToolTip = on ? "Выключить запись событий" : "Включить запись событий";
            status.Text = message ?? (journal == null ? "В этом режиме журнал недоступен." :
                journal.StorageError ? "Не удалось записать журнал. Проверьте доступ к диску и свободное место." :
                on ? "Только на этом ПК · до 1 МБ · старые записи заменяются" :
                "Новые события не записываются. Прежние записи можно сохранить или очистить.");
            row.IsEnabled = toggle.IsEnabled = journal != null;
        }

        async Task Run(Func<OrbitDiagnostics.Journal, string?> task)
        {
            if (journal == null || !row.IsEnabled) return;
            toggle.IsEnabled = row.IsEnabled = false;
            status.Text = "Подождите…";
            try { Refresh(await Task.Run(() => task(journal))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
                System.Security.SecurityException or ArgumentException)
            { Refresh("Операция не удалась. Проверьте свободное место и права на папку."); }
        }
        toggle.Click += async (_,_) => await Run(log => { log.SetEnabled(!log.Enabled); return null; });
        clear.Click += async (_,_) =>
        {
            if (Window.GetWindow(card) is not {} owner) return;
            bool previous = modal;
            modal = true;
            try
            {
                if (MessageBox.Show(owner,"Удалить журнал с этого ПК? Сохранённые ZIP останутся.",
                    "Диагностика Orbit",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No) == MessageBoxResult.Yes)
                    await Run(log => { log.Clear(); return "Журнал очищен."; });
            }
            finally { modal = previous; }
        };
        export.Click += async (_,_) =>
        {
            if (Window.GetWindow(card) is not {} owner) return;
            bool previous = modal;
            modal = true;
            try
            {
                var picker = new SaveFileDialog { Title="Собрать логи Orbit", FileName=$"Orbit-Windows-{DateTime.UtcNow:yyyyMMdd-HHmmss}Z.zip",
                    Filter="Архив ZIP|*.zip", DefaultExt=".zip", AddExtension=true, OverwritePrompt=true };
                if (picker.ShowDialog(owner) != true) return;
                string path = picker.FileName;
                if (!string.Equals(Path.GetExtension(path),".zip",StringComparison.OrdinalIgnoreCase))
                { Refresh("Выберите имя файла с расширением .zip."); return; }
                await Run(log => log.Export(path) == 0 ? "Записей пока нет. Включите журнал и повторите проблему." :
                    "Архив сохранён. Для сравнения попросите друга собрать логи того же подключения.");
            }
            finally { modal = previous; }
        };
        Refresh();
        return card;
    }
}
