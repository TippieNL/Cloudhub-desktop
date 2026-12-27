using System.Windows.Forms;

namespace CloudHub.Desktop.UiTests;

/// <summary>Another program to drag files from: a window that offers the given files as Explorer does.</summary>
internal static class DragSource
{
    public const string Argument = "--drag-source";

    public static void Run(string[] files)
    {
        // Dragging only works on this kind of thread.
        var thread = new Thread(() =>
        {
            var label = new Label { Text = string.Join('\n', files.Select(Path.GetFileName)), Dock = DockStyle.Fill, TextAlign = System.Drawing.ContentAlignment.MiddleCenter };
            label.MouseDown += (_, _) => label.DoDragDrop(new DataObject(DataFormats.FileDrop, files), DragDropEffects.Copy | DragDropEffects.Move);
            using var window = new Form { Text = "Another program", StartPosition = FormStartPosition.Manual, Location = new(1450, 100), Size = new(400, 300), TopMost = true };
            window.Controls.Add(label);
            Application.Run(window);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }
}
