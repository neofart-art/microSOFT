using System.Runtime.InteropServices;
using System.Text;

namespace RdpShadowManager;

internal sealed class DiagnosticsWindow : Form
{
    private readonly TextBox view = new() {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill,
        MaxLength = int.MaxValue, AccessibleName = "Журнал диагностики", HideSelection = false
    };
    private readonly CheckBox follow = new() { Text = "Автопрокрутка", Checked = true, AutoSize = true };

    internal DiagnosticsWindow(string existing)
    {
        Text = "Диагностика";
        ClientSize = new(1000, 600);
        MinimumSize = new(450, 260);
        AutoScaleDimensions = new(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        var copy = new Button { Text = "Копировать всё", AutoSize = true };
        var save = new Button { Text = "Сохранить в файл", AutoSize = true };
        var controls = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new(6) };
        controls.Controls.AddRange([copy, save, follow]);
        Controls.Add(view);
        Controls.Add(controls);
        view.Text = existing;
        view.KeyDown += (_,args) =>
        {
            if (args.Control && args.KeyCode == Keys.A) { view.SelectAll(); args.SuppressKeyPress = true; }
        };
        copy.Click += (_,_) => TryAction(CopyAll);
        save.Click += (_,_) =>
        {
            using var dialog = new SaveFileDialog { Filter = "Текстовый журнал (*.txt)|*.txt", FileName = "RdpShadowManager-diagnostics.txt" };
            if (dialog.ShowDialog(this) == DialogResult.OK) TryAction(() => Save(dialog.FileName));
        };
        follow.CheckedChanged += (_,_) => { if (follow.Checked) ScrollToEnd(); };
        Shown += (_,_) => { if (follow.Checked) ScrollToEnd(); };
    }

    private void TryAction(Action action)
    {
        try { action(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Диагностика", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    internal string Journal => view.Text;
    internal void CopyAll() { if (view.TextLength > 0) Clipboard.SetText(view.Text); }
    internal void Save(string path) => File.WriteAllText(path, view.Text, new UTF8Encoding(false));

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int message, IntPtr wParam, IntPtr lParam);

    internal void Add(string record)
    {
        if (follow.Checked)
        {
            view.AppendText(record);
            ScrollToEnd();
            return;
        }
        // Replace the selection at the end without the automatic scrolling of AppendText.
        int line = (int)SendMessage(view.Handle, 0x00CE, IntPtr.Zero, IntPtr.Zero); // EM_GETFIRSTVISIBLELINE
        int start = view.SelectionStart, length = view.SelectionLength;
        view.Select(view.TextLength, 0);
        view.SelectedText = record;
        view.Select(start, length);
        int current = (int)SendMessage(view.Handle, 0x00CE, IntPtr.Zero, IntPtr.Zero);
        SendMessage(view.Handle, 0x00B6, IntPtr.Zero, (IntPtr)(line-current)); // EM_LINESCROLL
    }

    private void ScrollToEnd()
    {
        view.Select(view.TextLength, 0);
        view.ScrollToCaret();
    }
}

internal sealed partial class MainForm
{
    private readonly StringBuilder diagnosticsJournal = new();
    private DiagnosticsWindow? diagnosticsWindow;

    internal DiagnosticsWindow OpenDiagnostics()
    {
        if (diagnosticsWindow is null || diagnosticsWindow.IsDisposed)
        {
            var window = new DiagnosticsWindow(diagnosticsJournal.ToString());
            window.FormClosed += (_,_) => { if (diagnosticsWindow == window) diagnosticsWindow = null; };
            diagnosticsWindow = window;
            window.Show(this);
        }
        if (diagnosticsWindow.WindowState == FormWindowState.Minimized)
            diagnosticsWindow.WindowState = FormWindowState.Normal;
        diagnosticsWindow.Activate();
        return diagnosticsWindow;
    }

    internal void Trace(string operationName, string computer, string detail, int code = 0)
    {
        string record = $"{DateTimeOffset.Now:O} | {operationName} | {computer} | код={code} | {detail}{Environment.NewLine}";
        diagnosticsJournal.Append(record);
        diagnosticsWindow?.Add(record);
    }
}
