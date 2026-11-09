using BackMaster.Core.Ipc;
using BackMaster.Platform;

namespace BackMaster.Tray;

/// <summary>
/// Asks for the unlock phrase and has the service check it. The tray never sees the
/// verifier; a wrong phrase leaves the settings closed and counts toward the lockout. An
/// accepted phrase returns a short-lived token, which the settings window needs to save.
/// </summary>
internal sealed class PhraseDialog : Form
{
    private readonly PipeClient _client;
    private readonly bool _allowFirstTimeSetup;
    private readonly TextBox _phrase;
    private readonly Label _message;
    private readonly Button _ok;

    public bool Unlocked { get; private set; }

    /// <summary>The service's token for this unlock; null in first-time setup.</summary>
    public string? Token { get; private set; }

    /// <summary>True when no phrase exists yet and the settings open only to set the first one.</summary>
    public bool SetupMode { get; private set; }

    /// <param name="allowFirstTimeSetup">
    /// When true, a service reply of <see cref="UnlockResult.NotConfigured"/> opens the
    /// settings instead of dead-ending, so an administrator can set the very first phrase.
    /// Only the elevated Start-menu path passes this; the student tray never does. The
    /// service checks elevation itself before accepting a first-time save, so this flag
    /// alone opens nothing.
    /// </param>
    public PhraseDialog(PipeClient client, bool allowFirstTimeSetup = false)
    {
        _client = client;
        _allowFirstTimeSetup = allowFirstTimeSetup;

        Text = "BackMaster";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = true;
        TopMost = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(new Label { Text = "Въведете фразата за достъп:", AutoSize = true, Margin = new Padding(0, 0, 0, 6) });
        if (allowFirstTimeSetup)
        {
            layout.Controls.Add(new Label
            {
                Text = "Първоначална настройка: ако още няма фраза, оставете полето празно и натиснете „Отвори“.",
                AutoSize = true,
                MaximumSize = new Size(320, 0),
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(0, 0, 0, 6),
            });
        }
        _phrase = new TextBox { UseSystemPasswordChar = true, Width = 320, MaxLength = 256 };
        layout.Controls.Add(_phrase);
        _message = new Label { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(320, 0), Margin = new Padding(0, 6, 0, 6) };
        layout.Controls.Add(_message);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        var cancel = new Button { Text = "Отказ", DialogResult = DialogResult.Cancel, AutoSize = true };
        _ok = new Button { Text = "Отвори", AutoSize = true };
        _ok.Click += async (_, _) => await TryUnlockAsync();
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(_ok);
        layout.Controls.Add(buttons);

        Controls.Add(layout);
        AcceptButton = _ok;
        CancelButton = cancel;
    }

    private async Task TryUnlockAsync()
    {
        string phrase = _phrase.Text;
        // An empty box is only meaningful for first-time setup, where there is no phrase yet.
        if (phrase.Length == 0 && !_allowFirstTimeSetup) return;

        _ok.Enabled = _phrase.Enabled = false;
        _message.ForeColor = SystemColors.GrayText;
        _message.Text = "Проверка…";
        var response = await _client.UnlockAsync(phrase);
        _phrase.Clear();
        _ok.Enabled = _phrase.Enabled = true;
        _message.ForeColor = Color.Firebrick;

        switch (response?.Unlock)
        {
            case UnlockResult.Accepted:
                Token = response.Token;
                Unlocked = true;
                Close();
                return;
            case UnlockResult.Rejected:
                _message.Text = "Грешна фраза.";
                break;
            case UnlockResult.LockedOut:
                _message.Text = $"Твърде много грешни опити. Опитайте отново след {response.RetryAfterSeconds} сек.";
                break;
            case UnlockResult.NotConfigured:
                if (_allowFirstTimeSetup)
                {
                    // First run: no phrase exists yet, so let the elevated administrator in to set one.
                    SetupMode = true;
                    Unlocked = true;
                    Close();
                    return;
                }
                _message.Text = "Не е зададена фраза. Администраторът трябва да отвори „BackMaster Settings (Administrator)“ от менюто Старт и да зададе фраза.";
                break;
            case UnlockResult.Tampered:
                _message.Text = "Файлът с фразата липсва или е повреден, въпреки че фраза вече е била зададена. " +
                    "Настройките остават заключени. Администраторът трябва да нулира фразата със scripts\\Remove-BackMaster.ps1 -ResetPhrase.";
                break;
            default:
                _message.Text = "Службата на BackMaster не отговаря. Администраторът може да отвори „BackMaster Settings (Administrator)“ от менюто Старт.";
                break;
        }
        _phrase.Focus();
    }
}
