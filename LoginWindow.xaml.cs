using System.Windows;

namespace EnglishPlayer;

public partial class LoginWindow : Window
{
    public LoginWindow() => InitializeComponent();

    void Login_Click(object s, RoutedEventArgs e)
    {
        try { ClaudeAuth.OpenLoginConsole(); Msg.Text = "로그인을 마치면 [완료]"; }
        catch (Exception ex) { Msg.Text = ex.Message; }
    }

    async void Done_Click(object s, RoutedEventArgs e)
    {
        Msg.Text = "로그인 상태 확인 중…";
        var (st, _) = await ClaudeAuth.CheckAsync();
        if (st == ClaudeAuth.State.LoggedIn) { DialogResult = true; return; }
        Msg.Text = st == ClaudeAuth.State.NotInstalled ? "Claude Code가 없어요" : "아직 로그인되지 않았어요";
    }
}
