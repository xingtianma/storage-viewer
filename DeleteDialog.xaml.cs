using System.Windows;
using System.Windows.Interop;
using StorageViewer.Core;

namespace StorageViewer;

public enum DeleteChoice { None, RecycleBin, Permanent }

public partial class DeleteDialog : Window
{
    public DeleteChoice Choice { get; private set; } = DeleteChoice.None;

    public DeleteDialog(string name, string path, string size, string? warning)
    {
        InitializeComponent();
        HeadingText.Text = $"Delete \"{name}\"? ({size})";
        PathText.Text = path;
        if (warning != null)
        {
            WarningText.Text = warning;
            WarningBox.Visibility = Visibility.Visible;
        }
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle);
    }

    private void Recycle_Click(object sender, RoutedEventArgs e) { Choice = DeleteChoice.RecycleBin; DialogResult = true; }
    private void Permanent_Click(object sender, RoutedEventArgs e) { Choice = DeleteChoice.Permanent; DialogResult = true; }
    private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
}
