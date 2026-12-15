using System.Windows;

namespace EnglishPlayer;

public partial class LoginWindow : Window
{
    public LoginWindow() => InitializeComponent();

    void Login_Click(object s, RoutedEventArgs e)
    {
        try { ClaudeAuth.OpenLoginConsole(); Msg.Text = "로그인 창을 열었어요. 끝나면 [완료]를 눌러 주세요."; }
        catch (Exception ex) { Msg.Text = ex.Message; }
    }

    async void Done_Click(object s, RoutedEventArgs e)
    {
        Msg.Text = "로그인 상태 확인 중…";
        var (st, _) = await ClaudeAuth.CheckAsync();
        if (st == ClaudeAuth.State.LoggedIn) { DialogResult = true; return; }
        Msg.Text = st == ClaudeAuth.State.NotInstalled ? "Claude Code가 설치되어 있지 않아요." : "아직 로그인되지 않았어요. 로그인 창에서 마무리해 주세요.";
    }
}
