using System.Globalization;
using BackMaster.Core.Companion;
using BackMaster.Core.Filtering;
using BackMaster.Core.Hotkeys;
using BackMaster.Core.Ipc;
using BackMaster.Core.Policy;
using BackMaster.Core.Scheduling;
using BackMaster.Core.Security;
using BackMaster.Platform;

namespace BackMaster.Tray;

/// <summary>
/// The administrator's settings. Opening it needs the phrase on both paths — the tray and
/// the elevated Start-menu shortcut alike. The window never writes anything itself: it
/// sends the settings to the service together with the token the phrase earned, and the
/// service (the only writer of the protected files) saves them. Windows administrator
/// rights are neither needed nor sufficient, because students have them too.
/// </summary>
internal sealed class SettingsForm : Form
{
    private static readonly CultureInfo Bulgarian = CultureInfo.GetCultureInfo("bg-BG");

    private sealed record Choice<T>(T Value, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly DataPaths _paths;
    private readonly CompanionMessages _messages;
    private readonly ClassroomPolicy _original;
    private readonly PipeClient _client;
    private string? _token;
    private bool _setupMode;

    private readonly ComboBox _mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly TextBox _timeZone = new() { Width = 260 };
    private readonly DataGridView _periods = new()
    {
        Dock = DockStyle.Fill,
        AutoGenerateColumns = false,
        AllowUserToAddRows = true,
        AllowUserToDeleteRows = true,
        RowHeadersWidth = 28,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
    };
    private readonly TextBox _aiDomains = MultilineBox();
    private readonly TextBox _otherDomains = MultilineBox();
    private readonly TextBox _blockedApps = MultilineBox();
    private readonly TextBox _hotkey = new() { ReadOnly = true, Width = 260, BackColor = SystemColors.Window };
    private readonly Label _hotkeyHint = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
    private readonly TextBox _newPhrase = new() { UseSystemPasswordChar = true, Width = 260, MaxLength = 256 };
    private readonly TextBox _confirmPhrase = new() { UseSystemPasswordChar = true, Width = 260, MaxLength = 256 };
    private readonly Label _status = new() { AutoSize = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Button _save = new() { Text = "Запази…", AutoSize = true };
    private readonly Button _allowRemoval = new() { Text = "Разреши премахване…", AutoSize = true };

    /// <param name="token">From the accepted unlock; saving without one is refused by the service.</param>
    /// <param name="setupMode">No phrase exists yet: the first save must set one.</param>
    public SettingsForm(DataPaths paths, CompanionMessages messages, PipeClient? client = null, string? token = null, bool setupMode = false)
    {
        _paths = paths;
        _messages = messages;
        _client = client ?? new PipeClient();
        _token = token;
        _setupMode = setupMode;
        string? loadError = null;
        try
        {
            _original = PolicyStore.LoadOrDefault(paths);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _original = ClassroomPolicy.Default;
            loadError = e.Message;
        }

        Text = "BackMaster — настройки" + (_setupMode ? " (първоначална настройка)" : "");
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(620, 520);
        MinimumSize = new Size(560, 460);
        TopMost = true;

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(ScheduleTab());
        tabs.TabPages.Add(SitesTab());
        tabs.TabPages.Add(AppsTab());
        tabs.TabPages.Add(AccessTab());

        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 3, Padding = new Padding(8) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var cancel = new Button { Text = "Затвори", AutoSize = true, DialogResult = DialogResult.Cancel };
        cancel.Click += (_, _) => Close();
        _save.Click += async (_, _) => await SaveAsync();
        bottom.Controls.Add(_status, 0, 0);
        bottom.Controls.Add(_save, 1, 0);
        bottom.Controls.Add(cancel, 2, 0);

        Controls.Add(tabs);
        Controls.Add(bottom);
        CancelButton = cancel;

        Fill(_original);
        if (loadError is not null)
            MessageBox.Show(this, "policy.json не може да бъде прочетен; показани са стандартните настройки.\n\n" + loadError, "BackMaster", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        Shown += async (_, _) => await ShowServiceStatusAsync();
    }

    private TabPage ScheduleTab()
    {
        _mode.Items.AddRange(new object[]
        {
            new Choice<EnforcementMode>(EnforcementMode.Scheduled, "По график (само по време на час)"),
            new Choice<EnforcementMode>(EnforcementMode.AlwaysOn, "Винаги включено"),
            new Choice<EnforcementMode>(EnforcementMode.AlwaysOff, "Изключено"),
        });

        var days = Enum.GetValues<DayOfWeek>()
            .Select(d => new Choice<DayOfWeek>(d, Bulgarian.DateTimeFormat.GetDayName(d)))
            .ToList();
        _periods.Columns.Add(new DataGridViewComboBoxColumn
        {
            HeaderText = "Ден",
            DataSource = days,
            ValueMember = nameof(Choice<DayOfWeek>.Value),
            DisplayMember = nameof(Choice<DayOfWeek>.Name),
            ValueType = typeof(DayOfWeek),
            FillWeight = 50,
        });
        _periods.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Начало (ЧЧ:ММ)", FillWeight = 25 });
        _periods.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Край (ЧЧ:ММ)", FillWeight = 25 });
        _periods.DataError += (_, e) => e.ThrowException = false;

        var grid = Grid(3);
        grid.Controls.Add(Caption("Режим:"), 0, 0);
        grid.Controls.Add(_mode, 1, 0);
        grid.Controls.Add(Caption("Часова зона:"), 0, 1);
        grid.Controls.Add(_timeZone, 1, 1);
        grid.Controls.Add(Caption("Часове:"), 0, 2);
        grid.Controls.Add(_periods, 1, 2);
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        return Page("График", grid);
    }

    private TabPage SitesTab()
    {
        var grid = Grid(3);
        grid.Controls.Add(Hint("По един домейн на ред. Блокира се и www. вариантът; другите поддомейни се добавят отделно. Блокирането важи само по време на час."), 0, 0);
        grid.SetColumnSpan(grid.GetControlFromPosition(0, 0)!, 2);
        grid.Controls.Add(Caption("AI асистенти:"), 0, 1);
        grid.Controls.Add(_aiDomains, 1, 1);
        grid.Controls.Add(Caption("Други сайтове:"), 0, 2);
        grid.Controls.Add(_otherDomains, 1, 2);
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 40));
        return Page("Сайтове", grid);
    }

    private TabPage AppsTab()
    {
        var grid = Grid(2);
        grid.Controls.Add(Hint("По едно име на програма на ред, без пътя (например steam, Minecraft, RobloxPlayerBeta). " +
            "Може да се ползва * (например *BeachBuggy*). Програмите се затварят веднага и по всяко време, " +
            "освен когато режимът е „Изключено“. Критични системни процеси на Windows никога не се затварят."), 0, 0);
        grid.SetColumnSpan(grid.GetControlFromPosition(0, 0)!, 2);
        grid.Controls.Add(Caption("Блокирани програми:"), 0, 1);
        grid.Controls.Add(_blockedApps, 1, 1);
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        return Page("Игри и програми", grid);
    }

    private TabPage AccessTab()
    {
        _hotkey.KeyDown += CaptureHotkey;
        _hotkey.PreviewKeyDown += (_, e) => e.IsInputKey = true;

        _allowRemoval.Click += async (_, _) => await AllowRemovalAsync();

        var grid = Grid(7);
        grid.Controls.Add(Caption("Клавишна комбинация:"), 0, 0);
        grid.Controls.Add(_hotkey, 1, 0);
        grid.Controls.Add(_hotkeyHint, 1, 1);
        grid.Controls.Add(Caption("Нова фраза:"), 0, 2);
        grid.Controls.Add(_newPhrase, 1, 2);
        grid.Controls.Add(Caption("Повторете фразата:"), 0, 3);
        grid.Controls.Add(_confirmPhrase, 1, 3);
        grid.Controls.Add(Hint(_setupMode
            ? "Все още няма зададена фраза — задайте я тук. Без нея настройките не могат да бъдат записани."
            : "Оставете полетата празни, за да запазите сегашната фраза. Пази се само неин хеш (PBKDF2-SHA256), достъпен само за службата на BackMaster."), 1, 4);
        grid.Controls.Add(Caption("Премахване:"), 0, 5);
        grid.Controls.Add(_allowRemoval, 1, 5);
        grid.Controls.Add(Hint("Без тази стъпка BackMaster не може да бъде деинсталиран (msiexec /x отказва). " +
            "Бутонът разрешава премахването за 15 минути и може веднага да стартира деинсталирането."), 1, 6);
        return Page("Достъп", grid);
    }

    private void Fill(ClassroomPolicy p)
    {
        _mode.SelectedItem = _mode.Items.Cast<Choice<EnforcementMode>>().First(c => c.Value == p.Schedule.Mode);
        _timeZone.Text = p.Schedule.TimeZone;
        _periods.Rows.Clear();
        foreach (var period in p.Schedule.Periods) _periods.Rows.Add(period.Day, period.Start, period.End);
        _aiDomains.Lines = p.Filtering.AiDomains.ToArray();
        _otherDomains.Lines = p.Filtering.BlockedDomains.ToArray();
        _blockedApps.Lines = p.Apps.BlockedProcesses.ToArray();
        _hotkey.Text = p.Access.Hotkey;
        _hotkeyHint.Text = "Щракнете в полето и натиснете новата комбинация (Ctrl или Alt + буква, цифра или F1–F24).";
    }

    private void CaptureHotkey(object? sender, KeyEventArgs e)
    {
        e.SuppressKeyPress = true;
        e.Handled = true;
        string? key = e.KeyCode switch
        {
            >= Keys.A and <= Keys.Z => e.KeyCode.ToString(),
            >= Keys.D0 and <= Keys.D9 => ((char)('0' + (e.KeyCode - Keys.D0))).ToString(),
            >= Keys.F1 and <= Keys.F24 => e.KeyCode.ToString(),
            _ => null,
        };
        if (key is null) return; // a lone modifier; wait for the real key

        var parts = new List<string>();
        if (e.Control) parts.Add("Ctrl");
        if (e.Alt) parts.Add("Alt");
        if (e.Shift) parts.Add("Shift");
        parts.Add(key);
        string text = string.Join('+', parts);
        if (HotkeyGesture.TryParse(text, out var g, out var error))
        {
            _hotkey.Text = g.ToString();
            _hotkeyHint.ForeColor = SystemColors.GrayText;
            _hotkeyHint.Text = "Новата комбинация влиза в сила след запис.";
        }
        else
        {
            _hotkeyHint.ForeColor = Color.Firebrick;
            _hotkeyHint.Text = $"{text}: изберете комбинация с Ctrl или Alt.";
        }
    }

    internal ClassroomPolicy ReadForm(List<string> errors)
    {
        var periods = new List<PeriodSpec>();
        foreach (DataGridViewRow row in _periods.Rows)
        {
            if (row.IsNewRow) continue;
            if (row.Cells[0].Value is not DayOfWeek day)
            {
                errors.Add($"Ред {row.Index + 1}: изберете ден.");
                continue;
            }
            periods.Add(new PeriodSpec(day, row.Cells[1].Value?.ToString()?.Trim() ?? "", row.Cells[2].Value?.ToString()?.Trim() ?? ""));
        }

        return _original with
        {
            Schedule = new ScheduleSection(((Choice<EnforcementMode>)_mode.SelectedItem!).Value, _timeZone.Text.Trim(), periods),
            Filtering = new FilteringSection(Domains(_aiDomains), Domains(_otherDomains)),
            Access = new AccessSection(_hotkey.Text),
            Apps = new AppSection(AppNames(_blockedApps)),
        };
    }

    /// <summary>Trims each line and drops blanks and duplicates, keeping the names as typed.</summary>
    private static List<string> AppNames(TextBox box) =>
        box.Lines.Select(l => l.Trim()).Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Normalizes each line; unusable lines are kept as typed so validation names them.</summary>
    private static List<string> Domains(TextBox box) =>
        box.Lines.Select(l => l.Trim()).Where(l => l.Length > 0)
            .Select(l => DomainName.Normalize(l) ?? l)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private async Task SaveAsync()
    {
        var errors = new List<string>();
        var policy = ReadForm(errors);
        errors.AddRange(PolicyLoader.Errors(policy));

        string phrase = _newPhrase.Text;
        if (phrase.Length > 0 || _confirmPhrase.Text.Length > 0)
        {
            if (phrase != _confirmPhrase.Text) errors.Add("Двете полета за фраза не съвпадат.");
            else if (PhraseVerifier.Weakness(phrase) is { } why) errors.Add(why);
        }
        else if (_setupMode)
        {
            errors.Add("Това е първоначалната настройка: задайте фраза в раздел „Достъп“.");
        }
        if (errors.Count > 0)
        {
            MessageBox.Show(this, string.Join("\n", errors), "Проверете настройките", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        UseWaitCursor = true;
        _save.Enabled = false;
        _status.Text = "Записване…";
        string? failure;
        try
        {
            // Only the verifier (a salted hash) travels to the service, never the phrase.
            string? verifier = phrase.Length > 0 ? await Task.Run(() => PhraseVerifier.Create(phrase)) : null;
            var response = await _client.SaveAsync(_token, PolicyLoader.Serialize(policy), verifier);
            failure = response switch
            {
                null => "Службата на BackMaster не отговаря; нищо не е записано.",
                { Save: SaveResult.Saved } => null,
                { Save: SaveResult.Unauthorized } => "Записът е отказан: сесията изтече или фразата беше сменена. Затворете прозореца и отключете отново с фразата.",
                { Save: SaveResult.Invalid } r => "Настройките са отхвърлени: " + r.Error,
                var r => "Настройките не бяха записани: " + r.Error,
            };

            // After first-time setup there is a phrase but no token yet; unlock with the
            // phrase just set, so further saves from this window keep working.
            if (failure is null && _setupMode)
            {
                _setupMode = false;
                _token = (await _client.UnlockAsync(phrase))?.Token;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            failure = e.Message;
        }
        finally
        {
            UseWaitCursor = false;
            _save.Enabled = true;
        }

        if (failure is null)
        {
            _newPhrase.Clear();
            _confirmPhrase.Clear();
            _status.Text = "Записано. Службата прилага промените до няколко секунди.";
            MessageBox.Show(this, "Настройките са записани.", "BackMaster", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            _status.Text = failure;
        }
    }

    /// <summary>
    /// Asks the service to open the 15-minute uninstall window (it checks this window's token,
    /// which only the phrase earns), then offers to start the uninstall straight away.
    /// </summary>
    private async Task AllowRemovalAsync()
    {
        if (_token is null)
        {
            MessageBox.Show(this, "Първо задайте фраза и запазете настройките.", "BackMaster", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(this,
                "Това разрешава премахването на BackMaster от този компютър за следващите 15 минути.\n\nПродължаване?",
                "Премахване на BackMaster", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        _allowRemoval.Enabled = false;
        UseWaitCursor = true;
        string? failure;
        try
        {
            var response = await _client.AllowUninstallAsync(_token);
            failure = response switch
            {
                null => "Службата на BackMaster не отговаря; премахването не е разрешено.",
                { Ok: true } => null,
                var r when r.Error?.StartsWith("Not authorised", StringComparison.Ordinal) == true =>
                    "Сесията изтече. Затворете прозореца и отключете отново с фразата.",
                var r => "Премахването не е разрешено: " + r.Error,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            failure = e.Message;
        }
        finally
        {
            UseWaitCursor = false;
            _allowRemoval.Enabled = true;
        }

        if (failure is not null)
        {
            _status.Text = failure;
            MessageBox.Show(this, failure, "BackMaster", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _status.Text = "Премахването е разрешено за 15 минути.";
        string? code = InstalledProduct.FindProductCode();
        if (code is null)
        {
            MessageBox.Show(this,
                "Премахването е разрешено за следващите 15 минути, но инсталацията на BackMaster не беше открита. " +
                "Деинсталирайте с файла, от който е инсталиран:\n\nmsiexec /x BackMaster.msi",
                "BackMaster", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var now = MessageBox.Show(this,
            "Премахването е разрешено за следващите 15 минути.\n\nДа започне ли деинсталирането сега?\n\n" +
            "(Ако изберете „Не“, деинсталирайте до 15 минути с командата:\n" + InstalledProduct.UninstallCommand(code) + ")",
            "Премахване на BackMaster", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (now != DialogResult.Yes) return;

        try
        {
            InstalledProduct.StartUninstall(code);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // UAC declined, or msiexec could not start; the window stays open for a retry.
            _status.Text = "Деинсталирането не стартира: " + e.Message;
            return;
        }
        // This process runs from the install folder too; leave so its files can be removed.
        Application.Exit();
    }

    private async Task ShowServiceStatusAsync()
    {
        var response = await new PipeClient().StatusAsync();
        var s = response?.Status;
        _status.Text = s is null
            ? _messages.TrayUnreachable
            : _messages.TrayText(s) + $" · блокирани домейни: {s.BlockedDomainCount}" + (s.PolicyError is null ? "" : " · ГРЕШКА в policy.json");
    }

    private static TextBox MultilineBox() => new()
    {
        Multiline = true,
        ScrollBars = ScrollBars.Vertical,
        AcceptsReturn = true,
        Dock = DockStyle.Fill,
        WordWrap = false,
    };

    private static TableLayoutPanel Grid(int rows)
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = rows, Padding = new Padding(8) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return grid;
    }

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(3, 7, 8, 3) };

    private static Label Hint(string text) => new() { Text = text, AutoSize = true, MaximumSize = new Size(520, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 6, 3, 6) };

    private static TabPage Page(string title, Control content)
    {
        var page = new TabPage(title);
        page.Controls.Add(content);
        return page;
    }
}
