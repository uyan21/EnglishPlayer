using System.Windows;
using System.Windows.Input;

namespace EnglishPlayer;

/// <summary>패치 노트: the whole CHANGELOG (설정) or what a new version changed (first start after an update).</summary>
public partial class PatchNotesWindow : Window
{
    public PatchNotesWindow(string head, IEnumerable<PatchNotes.Section> secs)
    {
        InitializeComponent();
        Title = head; HeadText.Text = head;
        Scroll.Content = PatchNotes.Render(secs, 14);
    }

    void Close_Click(object s, RoutedEventArgs e) => Close();
    void Window_PreviewKeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Escape) { Close(); e.Handled = true; } }
}
