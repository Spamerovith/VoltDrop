using System.Windows;

namespace VoltDrop;

/// <summary>Вопрос с двумя ответами. Закрытие окна и Esc означают отказ, Enter ничего не подтверждает случайно.</summary>
public partial class ConfirmWindow : Window
{
    ConfirmWindow() => InitializeComponent();

    /// <param name="owner">null — главное окно скрыто: вопрос появится поверх других окон, но не заберёт у них ввод.</param>
    public static bool Ask(Window? owner, string title, string text, string yes, string no)
    {
        var window = new ConfirmWindow
        {
            Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ShowActivated = owner is not null,
            Topmost = owner is null,
        };
        window.Heading.Text = title;
        window.Message.Text = text;
        window.YesButton.Content = yes;
        window.NoButton.Content = no;
        window.SourceInitialized += (_, _) => MainWindow.UseDarkTitleBar(window);
        if (owner is not null) window.Loaded += (_, _) => window.NoButton.Focus();
        return window.ShowDialog() == true;
    }

    void OnYes(object sender, RoutedEventArgs e) => DialogResult = true;
}
