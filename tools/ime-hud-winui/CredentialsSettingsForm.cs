using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Translate;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Lat3ncyToolbox.ImeHudWinUi;

/// <summary>Write-only inputs: persisted credentials never enter this process.</summary>
internal sealed class CredentialsSettingsForm
{
    public StackPanel Root { get; } = new() { Spacing = 8, Padding = new Thickness(24, 0, 24, 8) };
    readonly Dictionary<string, Dictionary<string, (PasswordBox input, TextBlock state)>> _providers = new();
    readonly Dictionary<string, Expander> _searchGroups = new();
    public string Revision { get; private set; }
    public bool HasChanges => _providers.Values.Any(fields => fields.Values.Any(item => item.input.Password.Length > 0));
    public event Action? Edited;
    public event Action<string>? ClearRequested;

    public CredentialsSettingsForm(JsonElement data)
    {
        Revision = data.GetProperty("revision").GetString()!;
        Root.Children.Add(SettingsUi.Hint("密钥仅加密保存在本机 Windows DPAPI 保险库中，不写入配置文件，不回显已有值。填写后离开文本框自动保存；留空保留原值。恢复默认保留密钥。Google 保底与本地 Ollama 无需密钥。"));
        foreach (JsonElement provider in data.GetProperty("providers").EnumerateArray())
        {
            string id = provider.GetProperty("id").GetString()!;
            string label = provider.GetProperty("label").GetString()!;
            var panel = new StackPanel { Spacing = 8 };
            var fields = new Dictionary<string, (PasswordBox input, TextBlock state)>(); _providers[id] = fields;
            foreach (JsonElement field in provider.GetProperty("fields").EnumerateArray())
            {
                string key = field.GetProperty("id").GetString()!;
                var input = new PasswordBox { Header = field.GetProperty("label").GetString(), MaxLength = 2048,
                    PlaceholderText = "输入新值以替换；留空保持原值", HorizontalAlignment = HorizontalAlignment.Stretch,
                    PasswordRevealMode = PasswordRevealMode.Hidden };
                AutomationProperties.SetName(input, label + " " + field.GetProperty("label").GetString());
                AutomationProperties.SetAutomationId(input, "credential_" + id + "_" + key);
                input.PasswordChanged += (_, _) => Edited?.Invoke();
                var state = SettingsUi.Hint(Describe(field));
                panel.Children.Add(input); panel.Children.Add(state); fields[key] = (input, state);
            }
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var testButton = new Button { Content = "测试连通" };
            var clearButton = new Button { Content = "清除已保存密钥" };
            var probeState = SettingsUi.Hint("");
            probeState.Visibility = Visibility.Collapsed;
            string providerId = id;
            testButton.Click += async (_, _) =>
            {
                testButton.IsEnabled = false;
                probeState.Text = "正在测试连通性…";
                probeState.Visibility = Visibility.Visible;
                try
                {
                    string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                    var engine = new TranslationEngine(repo);
                    var (_, msg) = await Task.Run(() => engine.TestProviderAsync(providerId));
                    probeState.Text = msg;
                }
                catch (Exception ex) { probeState.Text = "测试失败：" + ex.GetType().Name; }
                finally { testButton.IsEnabled = true; }
            };
            clearButton.Click += (_, _) => ClearRequested?.Invoke(providerId);
            actions.Children.Add(testButton);
            actions.Children.Add(clearButton);
            panel.Children.Add(actions);
            panel.Children.Add(probeState);
            var expander = new Expander { Header = label + "密钥", Content = panel,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            Root.Children.Add(expander); _searchGroups[id] = expander;
        }
    }
    static string Describe(JsonElement field) => field.GetProperty("source").GetString() switch
    { "environment" => "已配置 · 环境变量", "config" => "已配置 · 本机配置", "dpapi" => "已配置 · 加密保险库", _ => "尚未配置" };
    internal FrameworkElement? Reveal(string provider)
    {
        if (!_searchGroups.TryGetValue(provider, out var group)) return null;
        group.IsExpanded = true; return group;
    }

    public IEnumerable<string> DirtyProviders => _providers.Where(item => item.Value.Values.Any(entry => entry.input.Password.Length > 0)).Select(item => item.Key).ToArray();
    public object ReadRequest(string provider) => new { provider, revision = Revision,
        changes = _providers[provider].Where(item => item.Value.input.Password.Length > 0).ToDictionary(item => item.Key, item => item.Value.input.Password) };
    public void AcceptCommitted(JsonElement data, JsonElement submitted)
    {
        Revision = data.GetProperty("revision").GetString()!;
        string id = submitted.GetProperty("provider").GetString()!;
        foreach (var change in submitted.GetProperty("changes").EnumerateObject())
            if (_providers[id][change.Name].input.Password == change.Value.GetString()) _providers[id][change.Name].input.Password = "";
        foreach (var provider in data.GetProperty("providers").EnumerateArray())
            foreach (var field in provider.GetProperty("fields").EnumerateArray())
                _providers[provider.GetProperty("id").GetString()!][field.GetProperty("id").GetString()!].state.Text = Describe(field);
    }
    public void AcceptCleared(JsonElement data, string providerId)
    {
        Revision = data.GetProperty("revision").GetString()!;
        if (_providers.TryGetValue(providerId, out var fields))
            foreach (var entry in fields.Values) entry.input.Password = "";
        foreach (var provider in data.GetProperty("providers").EnumerateArray())
            foreach (var field in provider.GetProperty("fields").EnumerateArray())
                _providers[provider.GetProperty("id").GetString()!][field.GetProperty("id").GetString()!].state.Text = Describe(field);
    }
    public void RetargetRevision(string previous, string current) { if (Revision == previous) Revision = current; }
    internal void SetProbeValues(string suffix = "") { _providers["tencent"]["secret_id"].input.Password = "ISOLATED_NATIVE_ID" + suffix; _providers["tencent"]["secret_key"].input.Password = "ISOLATED_NATIVE_SECRET" + suffix; }
}
