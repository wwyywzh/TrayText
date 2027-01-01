using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TrayText;
using TrayText.Core.Models;
using TrayText.Core.Services;
using TrayText.Services;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        return RunAllTestsAsync().GetAwaiter().GetResult();
    }

    private static async Task<int> RunAllTestsAsync()
    {
        var passed = 0;
        var failed = 0;

        async Task RunTest(string name, Func<Task> test)
        {
            try
            {
                await test();
                Console.WriteLine($"[PASS] {name}");
                passed++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
                failed++;
            }
        }

        // 1. URL Normalization, OpenAI-Compatible Defaults & NeedsInitialSetup
        await RunTest("URL Normalization, OpenAI-Compatible Defaults & NeedsInitialSetup", () =>
        {
            var defaults = new AppSettings();
            AssertEqual("https://api.openai.com/v1", defaults.BaseUrl);
            AssertTrue(defaults.NeedsInitialSetup(), "Fresh settings should require initial setup");

            // HasCompletedInitialSetup=true must NOT mask missing model
            defaults.HasCompletedInitialSetup = true;
            AssertTrue(defaults.NeedsInitialSetup(), "Settings with empty model must still need setup");

            defaults.ApiKey = "sk-test-key-123";
            AssertTrue(defaults.NeedsInitialSetup(), "Missing model must still need setup");

            defaults.Model = "gpt-4o";
            AssertTrue(!defaults.NeedsInitialSetup(), "Configured settings should not prompt setup");

            // Local gateway without API key but with model is valid
            var localOllama = new AppSettings
            {
                BaseUrl = "http://127.0.0.1:11434/v1",
                ApiKey = string.Empty,
                Model = "qwen2.5:14b"
            };
            AssertTrue(!localOllama.NeedsInitialSetup(), "Local keyless gateway with model should not prompt setup");

            // Dynamic bilingual display name for built-in defaults, preserving user custom names
            var zhActions = TextAction.CreateDefaults("zh-CN");
            AssertEqual(6, zhActions.Count, "Built-in defaults should include 6 templates");
            AssertEqual("智能中英互译", zhActions[0].GetDisplayName(isEnglish: false));
            AssertEqual("Smart ZH ↔ EN", zhActions[0].GetDisplayName(isEnglish: true));
            AssertEqual("英文润色", zhActions[1].GetDisplayName(isEnglish: false));
            AssertEqual("Polish English", zhActions[1].GetDisplayName(isEnglish: true));
            AssertEqual("Translate to Chinese", zhActions[2].GetDisplayName(isEnglish: true));
            AssertEqual("Summarize", zhActions[3].GetDisplayName(isEnglish: true));
            AssertEqual("邮件总结", zhActions[4].GetDisplayName(isEnglish: false));
            AssertEqual("Email Summary", zhActions[4].GetDisplayName(isEnglish: true));
            AssertEqual("会议总结", zhActions[5].GetDisplayName(isEnglish: false));
            AssertEqual("Meeting Summary", zhActions[5].GetDisplayName(isEnglish: true));

            zhActions[1].Name = "邮件润色";
            AssertEqual("邮件润色", zhActions[1].GetDisplayName(isEnglish: true), "Custom action name must be preserved");

            AssertEqual("https://api.openai.com/v1/chat/completions",
                OpenAiCompatibleClient.NormalizeChatCompletionsUrl(AppSettings.DefaultOpenAiBaseUrl));
            AssertEqual("https://api.openai.com/v1/models",
                OpenAiCompatibleClient.NormalizeModelsUrl(AppSettings.DefaultOpenAiBaseUrl));
            AssertEqual("https://api.openai.com/v1/chat/completions",
                OpenAiCompatibleClient.NormalizeChatCompletionsUrl("https://api.openai.com"));
            AssertEqual("https://api.openai.com/v1/chat/completions",
                OpenAiCompatibleClient.NormalizeChatCompletionsUrl("https://api.openai.com/v1/"));
            AssertEqual("https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions",
                OpenAiCompatibleClient.NormalizeChatCompletionsUrl("https://dashscope.aliyuncs.com/compatible-mode/v1"));
            AssertEqual("https://custom.local/openai/v1/chat/completions",
                OpenAiCompatibleClient.NormalizeChatCompletionsUrl("https://custom.local/openai/v1/chat/completions"));
            AssertEqual("https://dashscope.aliyuncs.com/compatible-mode/v1/models",
                OpenAiCompatibleClient.NormalizeModelsUrl("https://dashscope.aliyuncs.com/compatible-mode/v1"));
            return Task.CompletedTask;
        });

        // 2. DPAPI Roundtrip
        await RunTest("DPAPI Credential Protection", () =>
        {
            const string secret = "sk-test-secret-1234567890-traytext";
            var enc = CredentialProtector.Protect(secret);
            AssertTrue(enc.StartsWith("dpapi:", StringComparison.Ordinal), "Encrypted blob should start with dpapi:");
            AssertTrue(!enc.Contains(secret, StringComparison.Ordinal), "Encrypted blob must not contain plaintext");
            AssertEqual(secret, CredentialProtector.Unprotect(enc));
            AssertEqual(string.Empty, CredentialProtector.Unprotect("invalid-blob"));
            AssertEqual(string.Empty, CredentialProtector.Protect(""));
            return Task.CompletedTask;
        });

        // 3. ThinkTagStreamParser split across chunks
        await RunTest("ThinkTagStreamParser Split Chunks", () =>
        {
            var parser = new ThinkTagStreamParser();
            var chunks = new[] { "<th", "ink>Analyze ", "step 1</th", "ink>\r\n\r\nPolished ", "sentence.<t" };
            var ans = new StringBuilder();
            var reas = new StringBuilder();
            foreach (var c in chunks)
            {
                var r = parser.Feed(c);
                ans.Append(r.AnswerDelta);
                reas.Append(r.ReasoningDelta);
            }
            var tail = parser.Flush();
            ans.Append(tail.AnswerDelta);
            reas.Append(tail.ReasoningDelta);

            AssertEqual("Analyze step 1", reas.ToString());
            AssertEqual("Polished sentence.<t", ans.ToString());
            return Task.CompletedTask;
        });

        // 4. BuildMessages & {{text}} placeholder
        await RunTest("Prompt & {{text}} Message Builder", () =>
        {
            var standard = new TextAction { Name = "Polish", Prompt = "Polish English." };
            var m1 = OpenAiCompatibleClient.BuildMessages(standard, "hello world");
            AssertEqual(2, m1.Count);
            AssertEqual("system", m1[0]["role"]);
            AssertEqual("user", m1[1]["role"]);
            AssertEqual("hello world", m1[1]["content"]);

            var templated = new TextAction { Name = "Custom", Prompt = "Rewrite formally:\n{{text}}\nDone." };
            var m2 = OpenAiCompatibleClient.BuildMessages(templated, "hi there");
            AssertEqual(1, m2.Count);
            AssertEqual("user", m2[0]["role"]);
            AssertEqual("Rewrite formally:\nhi there\nDone.", m2[0]["content"]);
            return Task.CompletedTask;
        });

        // 5. Settings & Actions Persistence
        await RunTest("Settings & Actions Persistence", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextTest_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var svc = new SettingsService(tempDir);
                var s = new AppSettings
                {
                    BaseUrl = "http://127.0.0.1:11434/v1",
                    ApiKey = "sk-my-api-key",
                    Model = "qwen2.5:14b",
                    DisableThinking = true,
                    CachedModels = [" gpt-4o ", "qwen3-32b", "GPT-4O", "", "deepseek-chat"],
                    ProxyMode = ProxyMode.Custom,
                    ProxyProtocol = ProxyProtocol.Socks5,
                    ProxyHost = "127.0.0.1",
                    ProxyPort = 10808,
                    ProxyUsername = "user1",
                    ProxyPassword = "proxy-secret-password",
                    MinimizeToTray = false,
                    UiLanguage = "en-US"
                };
                svc.SaveSettings(s);

                var rawJson = File.ReadAllText(svc.SettingsFilePath);
                AssertTrue(!rawJson.Contains("sk-my-api-key"), "API key must not be stored in plaintext");
                AssertTrue(!rawJson.Contains("proxy-secret-password"), "Proxy password must not be stored in plaintext");

                var loaded = svc.LoadSettings();
                AssertEqual("sk-my-api-key", loaded.ApiKey);
                AssertEqual("proxy-secret-password", loaded.ProxyPassword);
                AssertEqual(true, loaded.DisableThinking);
                AssertEqual(3, loaded.CachedModels.Count, "CachedModels must trim empties and deduplicate");
                AssertEqual("gpt-4o", loaded.CachedModels[0]);
                AssertEqual("qwen3-32b", loaded.CachedModels[1]);
                AssertEqual("deepseek-chat", loaded.CachedModels[2]);
                AssertEqual(ProxyMode.Custom, loaded.ProxyMode);
                AssertEqual(ProxyProtocol.Socks5, loaded.ProxyProtocol);
                AssertEqual(false, loaded.MinimizeToTray);
                AssertEqual("en-US", loaded.UiLanguage);

                // Multi-profile DPAPI encryption & switching check
                loaded.Profiles.Add(new ApiProfile
                {
                    Id = "deepseek",
                    Name = "DeepSeek",
                    BaseUrl = "https://api.deepseek.com/v1",
                    ApiKey = "sk-deepseek-secret-999",
                    Model = "deepseek-chat",
                    DisableThinking = true,
                    CachedModels = ["deepseek-chat", "deepseek-reasoner"]
                });
                AssertTrue(loaded.SwitchActiveProfile("deepseek"), "SwitchActiveProfile must succeed");
                svc.SaveSettings(loaded);
                var rawProfileJson = File.ReadAllText(svc.SettingsFilePath);
                AssertTrue(!rawProfileJson.Contains("sk-deepseek-secret-999"), "Profile API key must be DPAPI encrypted");
                var reloadedProfiles = svc.LoadSettings();
                AssertEqual(2, reloadedProfiles.Profiles.Count);
                AssertEqual("deepseek", reloadedProfiles.ActiveProfileId);
                AssertEqual("sk-deepseek-secret-999", reloadedProfiles.ApiKey);
                AssertEqual("deepseek-chat", reloadedProfiles.Model);

                var actions = svc.LoadActions();
                AssertEqual(6, actions.Count, "Default actions count");
                actions.Add(new TextAction { Name = "中译英", Prompt = "Translate to English.", IsEnabled = true });
                svc.SaveActions(actions);

                var reloadedActions = svc.LoadActions();
                AssertEqual(7, reloadedActions.Count);
                AssertEqual("中译英", reloadedActions[6].Name);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
            return Task.CompletedTask;
        });

        // 6. Mock OpenAI SSE Streaming (with empty choices[] usage frame), /models & English diagnostics
        await RunTest("Mock OpenAI SSE Streaming, Empty Choices Frame & English Diagnostics", async () =>
        {
            var port = GetFreePort();
            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            using var serverCts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await server.GetContextAsync();
                    }
                    catch
                    {
                        break;
                    }

                    if (ctx.Request.Url!.AbsolutePath == "/v1/models")
                    {
                        var body = """{"data":[{"id":"gpt-4o-mini"},{"id":"deepseek-r1"}]}""";
                        var bytes = Encoding.UTF8.GetBytes(body);
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                    else if (ctx.Request.Url.AbsolutePath == "/v1/chat/completions")
                    {
                        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                        var sseLines = new[]
                        {
                            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Checking grammar...\"}}]}\n\n",
                            "data: {\"choices\":[{\"delta\":{\"content\":\"<th\"}}]}\n\n",
                            "data: {\"choices\":[{\"delta\":{\"content\":\"ink>More thought</think>\\n\\nHello, \"}}]}\n\n",
                            "data: {\"choices\":[{\"delta\":{\"content\":\"this is polished!\"}}]}\n\n",
                            "data: {\"choices\":[],\"usage\":{\"total_tokens\":42}}\n\n",
                            "data: [DONE]\n\n"
                        };
                        foreach (var l in sseLines)
                        {
                            var bytes = Encoding.UTF8.GetBytes(l);
                            await ctx.Response.OutputStream.WriteAsync(bytes);
                            await ctx.Response.OutputStream.FlushAsync();
                        }
                        ctx.Response.Close();
                    }
                }
            });

            try
            {
                using var client = new OpenAiCompatibleClient();
                var settings = new AppSettings
                {
                    BaseUrl = $"http://127.0.0.1:{port}",
                    ApiKey = "test-key",
                    Model = "deepseek-r1",
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US"
                };

                var testRes = await client.TestConnectionAndListModelsAsync(settings, CancellationToken.None);
                AssertTrue(testRes.Success, "Connection test should succeed: " + testRes.Message);
                AssertTrue(testRes.Message.Contains("Connected", StringComparison.OrdinalIgnoreCase),
                    "English UI should receive English diagnostic message, got: " + testRes.Message);
                AssertEqual(2, testRes.Models.Count);

                var ans = new StringBuilder();
                var reas = new StringBuilder();
                await client.StreamActionAsync(
                    settings,
                    TextAction.CreateDefaults()[0],
                    "helo, this polished",
                    chunk =>
                    {
                        ans.Append(chunk.AnswerDelta);
                        reas.Append(chunk.ReasoningDelta);
                    },
                    CancellationToken.None);

                AssertEqual("Hello, this is polished!", ans.ToString());
                AssertEqual("Checking grammar...More thought", reas.ToString());
            }
            finally
            {
                serverCts.Cancel();
                server.Stop();
                await serverTask;
            }
        });

        // 7. Stalled SSE Stream Enforces Idle Read Timeout
        await RunTest("Stalled SSE Stream Enforces Read Timeout", async () =>
        {
            var port = GetFreePort();
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();

            var serverTask = Task.Run(async () =>
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                await using var stream = tcp.GetStream();
                var buf = new byte[4096];
                _ = await stream.ReadAsync(buf);
                var headers = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
                await stream.FlushAsync();
                await Task.Delay(1200);
            });

            try
            {
                using var client = new OpenAiCompatibleClient
                {
                    StreamReadTimeoutOverride = TimeSpan.FromMilliseconds(220)
                };
                var settings = new AppSettings
                {
                    BaseUrl = $"http://127.0.0.1:{port}/v1",
                    Model = "dummy",
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US"
                };

                var timedOut = false;
                try
                {
                    await client.StreamActionAsync(settings, TextAction.CreateDefaults()[0], "hello", _ => { }, CancellationToken.None);
                }
                catch (OpenAiClientException ex)
                {
                    timedOut = ex.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase);
                }

                AssertTrue(timedOut, "Stalled SSE stream should throw timeout OpenAiClientException");
            }
            finally
            {
                listener.Stop();
                await serverTask;
            }
        });

        // 8. HTML Login Page on /models Must Fail Connection Test
        await RunTest("HTML Login Page Rejected on /models Test", async () =>
        {
            var port = GetFreePort();
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();

            var serverTask = Task.Run(async () =>
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                await using var stream = tcp.GetStream();
                var buf = new byte[4096];
                _ = await stream.ReadAsync(buf);
                const string html = "<!DOCTYPE html><html><body>SSO Login Required</body></html>";
                var resp = $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(html)}\r\nConnection: close\r\n\r\n{html}";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(resp));
                await stream.FlushAsync();
            });

            try
            {
                using var client = new OpenAiCompatibleClient();
                var settings = new AppSettings
                {
                    BaseUrl = $"http://127.0.0.1:{port}/v1",
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US"
                };

                var res = await client.TestConnectionAndListModelsAsync(settings, CancellationToken.None);
                await serverTask;
                AssertTrue(!res.Success, "HTML login page must NOT be reported as successful connection");
                AssertTrue(res.Message.Contains("HTML", StringComparison.OrdinalIgnoreCase),
                    "Error message should mention HTML page, got: " + res.Message);
            }
            finally
            {
                listener.Stop();
            }
        });

        // 9. Independent Proxy Routing Verification
        await RunTest("Independent Proxy Routing Verification", async () =>
        {
            var proxyPort = GetFreePort();
            var proxyHit = false;
            string? seenRequestLine = null;

            using var proxyListener = new TcpListener(IPAddress.Loopback, proxyPort);
            proxyListener.Start();

            var proxyTask = Task.Run(async () =>
            {
                using var tcp = await proxyListener.AcceptTcpClientAsync();
                proxyHit = true;
                await using var stream = tcp.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                seenRequestLine = await reader.ReadLineAsync();
                while (true)
                {
                    var h = await reader.ReadLineAsync();
                    if (string.IsNullOrEmpty(h)) break;
                }

                const string json = """{"data":[{"id":"proxied-model"}]}""";
                var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\nConnection: close\r\n\r\n{json}";
                var bytes = Encoding.UTF8.GetBytes(resp);
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
            });

            try
            {
                using var client = new OpenAiCompatibleClient();
                var settings = new AppSettings
                {
                    BaseUrl = "http://mock-openai.example.test/v1",
                    ApiKey = "k",
                    Model = "proxied-model",
                    ProxyMode = ProxyMode.Custom,
                    ProxyProtocol = ProxyProtocol.Http,
                    ProxyHost = "127.0.0.1",
                    ProxyPort = proxyPort,
                    BypassProxyOnLocal = false
                };

                var res = await client.TestConnectionAndListModelsAsync(settings, CancellationToken.None);
                await proxyTask.WaitAsync(TimeSpan.FromSeconds(5));
                AssertTrue(proxyHit, "Custom independent proxy was not contacted");
                AssertTrue(res.Success, "Request through custom proxy should succeed: " + res.Message);
                AssertEqual(1, res.Models.Count);
                AssertEqual("proxied-model", res.Models[0]);
                AssertTrue(seenRequestLine?.Contains("http://mock-openai.example.test/v1/models", StringComparison.Ordinal) == true,
                    $"Proxy should receive absolute URI request line, got: {seenRequestLine}");
            }
            finally
            {
                proxyListener.Stop();
            }
        });

        // 10. MarkdownFlowRenderer handles >hello without hanging
        await RunTest("MarkdownFlowRenderer Blockquote Without Space (>hello)", () => RunOnStaThread(() =>
        {
            var doc = MarkdownFlowRenderer.Render(">hello\n>second line\n\nNormal paragraph\n>quoted after para");
            AssertTrue(doc.Blocks.Count >= 3, $"Expected at least 3 blocks, got {doc.Blocks.Count}");
        }));

        // 11. ApiSetupWindow Provider Switch, Fluent Theme & SettingsWindow History Cap UI
        await RunTest("WPF UI: ApiSetupWindow Isolation, Fluent Theme, Dark Markdown & History Cap", () => RunOnStaThread(() =>
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/TrayText;component/Themes/AppStyles.xaml", UriKind.Relative)
            });
            L.SetLanguage("en-US");

            // A. ApiSetupWindow OpenAI-compatible initialization & cached model restoration
            var settings = new AppSettings
            {
                BaseUrl = AppSettings.DefaultOpenAiBaseUrl,
                ApiKey = "sk-test-openai-key",
                Model = "gpt-4o",
                DisableThinking = true,
                CachedModels = ["gpt-4o", "gpt-4o-mini", "o3-mini"],
                UiLanguage = "en-US"
            };
            var emptyUrlSettings = settings.Clone();
            emptyUrlSettings.BaseUrl = string.Empty;
            using var ai = new OpenAiCompatibleClient();
            var setup = new ApiSetupWindow(emptyUrlSettings, ai);

            var baseUrlBox = (TextBox)setup.FindName("BaseUrlTextBox");
            var setupModelBox = (ComboBox)setup.FindName("ModelComboBox");
            AssertEqual(AppSettings.DefaultOpenAiBaseUrl, baseUrlBox.Text);
            AssertTrue(!baseUrlBox.IsReadOnly, "BaseUrlTextBox must be editable for any OpenAI-compatible provider");
            AssertEqual("sk-test-openai-key", ((PasswordBox)setup.FindName("ApiKeyPasswordBox")).Password);
            AssertEqual("gpt-4o", setupModelBox.Text);
            AssertEqual(3, setupModelBox.Items.Count, "ApiSetupWindow must restore cached model list");
            setup.Close();

            // B. Fluent Light / Dark Theme Switching, System Watcher & Dark Markdown
            ThemeService.ApplyTheme(AppThemeMode.Dark);
            AssertTrue(ThemeService.IsDark, "Dark mode should be active");
            var darkDoc = MarkdownFlowRenderer.Render("## Title\n>quote\n`code`\n- item", isDark: true);
            AssertTrue(darkDoc.Blocks.Count >= 4, "Dark Markdown should render all blocks");

            // System theme follow-mode live refresh test (Finding #5)
            var fakeOsDark = false;
            ThemeService.SystemDarkThemeDetectorOverride = () => fakeOsDark;
            try
            {
                ThemeService.ApplyTheme(AppThemeMode.System);
                AssertTrue(!ThemeService.IsDark, "System mode should start Light when OS is Light");

                fakeOsDark = true;
                ThemeService.RefreshSystemThemeIfFollowing();
                AssertTrue(ThemeService.IsDark, "System mode must update to Dark when OS switches to Dark");

                ThemeService.ApplyTheme(AppThemeMode.Light);
                ThemeService.RefreshSystemThemeIfFollowing();
                AssertTrue(!ThemeService.IsDark, "Explicit Light mode must NOT be overridden by OS Dark");
            }
            finally
            {
                ThemeService.SystemDarkThemeDetectorOverride = null;
            }

            ThemeService.ApplyTheme(AppThemeMode.Light);
            AssertTrue(!ThemeService.IsDark, "Light mode should be active");

            // C. SettingsWindow History Cap (N <= 20), MinWidth English Actions Layout (Finding #3),
            //    Live Dynamic Brush Updates (Finding #6), & History Re-Click Restore (Finding #4)
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextUiTest_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var settingsSvc = new SettingsService(tempDir);
                var histSvc = new HistoryService(tempDir);
                var updSvc = new UpdateService();
                var actions = TextAction.CreateDefaults("en-US");

                // Font Size Presets (Small / Normal / Large / ExtraLarge): dynamic resources, Markdown scaling & Settings cancel revert
                ThemeService.ApplyFontSize(AppFontSizePreset.Small);
                var smallEditor = (double)app.FindResource("EditorFontSize");
                var smallDoc = MarkdownFlowRenderer.Render("Hello world");
                ThemeService.ApplyFontSize(AppFontSizePreset.Normal);
                var normalEditor = (double)app.FindResource("EditorFontSize");
                var normalDoc = MarkdownFlowRenderer.Render("Hello world");
                ThemeService.ApplyFontSize(AppFontSizePreset.Large);
                var largeEditor = (double)app.FindResource("EditorFontSize");
                var largeDoc = MarkdownFlowRenderer.Render("Hello world");
                ThemeService.ApplyFontSize(AppFontSizePreset.ExtraLarge);
                var xlEditor = (double)app.FindResource("EditorFontSize");
                var xlDoc = MarkdownFlowRenderer.Render("Hello world");

                AssertTrue(smallEditor < normalEditor && normalEditor < largeEditor && largeEditor < xlEditor,
                    $"Font size presets must strictly increase: {smallEditor} < {normalEditor} < {largeEditor} < {xlEditor}");
                AssertTrue(smallDoc.FontSize < normalDoc.FontSize && normalDoc.FontSize < largeDoc.FontSize && largeDoc.FontSize < xlDoc.FontSize,
                    "Markdown FlowDocument FontSize must scale with preset");
                ThemeService.ApplyFontSize(AppFontSizePreset.Normal);

                var sw = new SettingsWindow(settings, actions, ai, updSvc, histSvc, "1.0.4", initialSectionIndex: SettingsWindow.SectionActions);
                var swModelBox = (ComboBox)sw.FindName("ModelComboBox");
                var swDisableThinking = (CheckBox)sw.FindName("DisableThinkingCheckBox");
                AssertEqual(3, swModelBox.Items.Count, "SettingsWindow must restore cached model list without re-fetching");
                AssertEqual("gpt-4o", swModelBox.Text, "SettingsWindow must keep selected model");
                AssertEqual(true, swDisableThinking.IsChecked, "SettingsWindow must restore DisableThinking checkbox");
                var settingsRoot = (FrameworkElement)sw.Content;
                settingsRoot.Measure(new Size(684, 500));
                settingsRoot.Arrange(new Rect(0, 0, 684, 500));
                settingsRoot.UpdateLayout();

                var actionNameBox = (TextBox)sw.FindName("ActionNameTextBox");
                var actionPromptBox = (TextBox)sw.FindName("ActionPromptTextBox");
                AssertTrue(actionNameBox.ActualWidth >= 150,
                    $"English SettingsWindow at MinWidth=700 must keep ActionNameTextBox wide enough to edit, got {actionNameBox.ActualWidth:F1}");
                AssertEqual(actionNameBox.FontSize, actionPromptBox.FontSize,
                    "Action prompt font size must match the rest of SettingsWindow text inputs");
                AssertEqual(13.5, actionPromptBox.FontSize,
                    "Action prompt must use the standard settings input font size instead of the main editor preset");

                var daysBox = (TextBox)sw.FindName("HistoryRetentionDaysTextBox");
                var decBtn = (Button)sw.FindName("HistoryDecButton");
                var incBtn = (Button)sw.FindName("HistoryIncButton");
                daysBox.Text = "500";
                AssertEqual("365", daysBox.Text, "Typing > 365 in HistoryRetentionDaysTextBox must clamp to 365");
                daysBox.Text = "9999999999999999999999";
                AssertEqual("365", daysBox.Text, "Overflowing all-digit string must clamp to 365 instead of resetting to default");
                daysBox.Text = "90";
                AssertEqual("90", daysBox.Text, "Valid retention days 90 should stay 90");
                daysBox.Text = "90a";
                AssertEqual("90", daysBox.Text, "Invalid non-digit text must restore prior valid value (90) rather than clobbering to 30");
                daysBox.Text = "0";
                AssertTrue(!decBtn.IsEnabled && incBtn.IsEnabled, "At 0 days, decrement must be disabled and increment enabled");
                daysBox.Text = "";
                AssertTrue(!decBtn.IsEnabled && incBtn.IsEnabled, "Clearing box from 0 must keep stepper states consistent");
                daysBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent, daysBox));
                AssertEqual("0", daysBox.Text, "LostFocus on empty box must restore last valid retention days");
                daysBox.Text = "30";

                // Selecting Large in Settings previews live, closing without Save reverts to original Normal
                ((RadioButton)sw.FindName("FontLargeRadio")).IsChecked = true;
                AssertEqual(AppFontSizePreset.Large, ThemeService.CurrentFontSizePreset, "FontLargeRadio should live-preview Large");
                AssertEqual(actionNameBox.FontSize, actionPromptBox.FontSize,
                    "Action prompt font size must stay aligned with settings UI under the Large preset");
                sw.Close();
                AssertEqual(AppFontSizePreset.Normal, ThemeService.CurrentFontSizePreset, "Closing Settings without Save must revert font preset");

                // MainWindow dynamic resource brush test (Finding #6), coalesced Markdown rebuild test,
                // & History persistence load + re-click / no-stuck-latch test
                histSvc.AddRecordAsync(new HistoryEntry
                {
                    ActionName = "Polish English",
                    InputText = "original source sentence",
                    OutputText = "polished output sentence",
                    IsStarred = true
                }, retentionDays: 30, persistHistory: true).GetAwaiter().GetResult();
                histSvc.AddRecordAsync(new HistoryEntry
                {
                    ActionName = "Summarize",
                    InputText = "second source sentence",
                    OutputText = "second output sentence"
                }, retentionDays: 30, persistHistory: true).GetAwaiter().GetResult();

                var mainWin = new MainWindow(settingsSvc, histSvc, ai, updSvc, settings, actions);
                AssertTrue(mainWin.FindName("ThemeToggleButton") is null,
                    "Theme quick-toggle button must not appear in the main window toolbar");
                AssertTrue(mainWin.FindName("InsertBackButton") is null,
                    "Insert-back button must be removed from the result toolbar");
                var statusText = (TextBlock)mainWin.FindName("StatusTextBlock");
                var statusDot = (System.Windows.Shapes.Ellipse)mainWin.FindName("StatusDot");
                var configDot = (System.Windows.Shapes.Ellipse)mainWin.FindName("ConfigStatusDot");

                ThemeService.ApplyTheme(AppThemeMode.Dark);
                var expectedDarkText = ((SolidColorBrush)app.FindResource("TextSecondaryBrush")).Color;
                var expectedDarkOk = ((SolidColorBrush)app.FindResource("StatusDotOkBrush")).Color;
                AssertEqual(expectedDarkText, ((SolidColorBrush)statusText.Foreground).Color,
                    "StatusTextBlock.Foreground must dynamically update on theme switch");
                AssertEqual(expectedDarkOk, ((SolidColorBrush)statusDot.Fill).Color,
                    "StatusDot.Fill must dynamically update on theme switch");
                AssertEqual(expectedDarkOk, ((SolidColorBrush)configDot.Fill).Color,
                    "ConfigStatusDot.Fill must dynamically update on theme switch");
                AssertEqual(Color.FromRgb(0x18, 0x18, 0x1B), ((SolidColorBrush)app.FindResource("PrimaryButtonFgBrush")).Color,
                    "Dark Monochrome PrimaryButtonFgBrush must invert to charcoal");
                ThemeService.ApplyTheme(AppThemeMode.Light);
                AssertEqual(Color.FromRgb(0xFF, 0xFF, 0xFF), ((SolidColorBrush)app.FindResource("PrimaryButtonFgBrush")).Color,
                    "Light Monochrome PrimaryButtonFgBrush must be white");

                // Color-themed top-left window icon live sync across open windows
                ThemeService.ApplyColorTheme(AppColorTheme.Azure);
                AssertTrue(ReferenceEquals(mainWin.Icon, ThemeService.GetThemedAppIconImageSource(AppColorTheme.Azure, ThemeService.IsDark)),
                    "MainWindow.Icon must update live when ColorTheme changes to Azure");
                ThemeService.ApplyColorTheme(AppColorTheme.Amber);
                AssertTrue(ReferenceEquals(mainWin.Icon, ThemeService.GetThemedAppIconImageSource(AppColorTheme.Amber, ThemeService.IsDark)),
                    "MainWindow.Icon must revert live when ColorTheme changes back to Amber");
                ThemeService.ApplyColorTheme(settings.ColorTheme);

                // Markdown rebuild count test (Finding #5):
                // 1) Re-applying unchanged Theme/FontSize must cause 0 rebuilds.
                // 2) Applying both Dark + Large together must coalesce to 1 rebuild.
                var viewer = (FlowDocumentScrollViewer)mainWin.FindName("MarkdownViewer");
                var historyList = (ListBox)mainWin.FindName("HistoryListBox");
                var inputBox = (TextBox)mainWin.FindName("InputTextBox");
                historyList.SelectedIndex = 0;
                AssertEqual("second source sentence", inputBox.Text, "Initial selection should restore newest history input");

                PumpDispatcher();
                var mdRebuilds = 0;
                var docProp = DependencyPropertyDescriptor.FromProperty(FlowDocumentScrollViewer.DocumentProperty, typeof(FlowDocumentScrollViewer));
                EventHandler onDocChanged = (_, _) => mdRebuilds++;
                docProp.AddValueChanged(viewer, onDocChanged);
                try
                {
                    ThemeService.ApplyTheme(AppThemeMode.Light);
                    ThemeService.ApplyFontSize(AppFontSizePreset.Normal);
                    PumpDispatcher();
                    AssertEqual(0, mdRebuilds, "No-op theme/font re-apply must trigger 0 Markdown rebuilds");

                    // Opening and closing Settings without changes must also trigger 0 rebuilds
                    var unchangedSw = new SettingsWindow(settings, actions, ai, updSvc, histSvc, "1.0.4", initialSectionIndex: SettingsWindow.SectionGeneral);
                    unchangedSw.Close();
                    PumpDispatcher();
                    AssertEqual(0, mdRebuilds, "Closing Settings without changes must trigger 0 Markdown rebuilds");

                    // Changing both theme AND font size in same tick must coalesce to 1 Markdown rebuild
                    ThemeService.ApplyTheme(AppThemeMode.Dark);
                    ThemeService.ApplyFontSize(AppFontSizePreset.Large);
                    PumpDispatcher();
                    AssertEqual(1, mdRebuilds, "Simultaneous theme+font change must coalesce to 1 Markdown rebuild");

                    ThemeService.ApplyTheme(AppThemeMode.Light);
                    ThemeService.ApplyFontSize(AppFontSizePreset.Normal);
                    PumpDispatcher();
                }
                finally
                {
                    docProp.RemoveValueChanged(viewer, onDocChanged);
                }

                // History re-click restore test & no sticky button-down latch test
                inputBox.Text = "modified draft text";
                AssertEqual("modified draft text", inputBox.Text);

                var mainRoot = (FrameworkElement)mainWin.Content;
                mainRoot.Measure(new Size(804, 580));
                mainRoot.Arrange(new Rect(0, 0, 804, 580));
                mainRoot.UpdateLayout();

                // Simulate mouse-down on inner Copy button without card mouse-up (drag outside) -> must NOT block subsequent selection!
                var innerBtn = new Button();
                var cardWithBtn = new ListBoxItem { DataContext = historyList.Items[0], IsSelected = true, Content = innerBtn };
                cardWithBtn.Measure(new Size(240, 80));
                cardWithBtn.Arrange(new Rect(0, 0, 240, 80));
                cardWithBtn.UpdateLayout();

                var downMethod = typeof(MainWindow).GetMethod("HistoryListBoxItem_PreviewMouseLeftButtonDown", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var upMethod = typeof(MainWindow).GetMethod("HistoryListBoxItem_PreviewMouseLeftButtonUp", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var btnMouseDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
                    Source = innerBtn
                };
                downMethod.Invoke(mainWin, [cardWithBtn, btnMouseDown]);

                // Now select the other card (index 1) -> must restore cleanly (proving no sticky latch)
                historyList.SelectedIndex = 1;
                AssertEqual("original source sentence", inputBox.Text, "Button mouse-down dragged outside must NOT block subsequent history selection");

                // Re-clicking already-selected card (index 1) must restore again after editing
                inputBox.Text = "edited again";
                var lbi = new ListBoxItem { DataContext = historyList.Items[1], IsSelected = true };
                var fakeMouseDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent, Source = lbi };
                var fakeMouseUp = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent, Source = lbi };
                downMethod.Invoke(mainWin, [lbi, fakeMouseDown]);
                upMethod.Invoke(mainWin, [lbi, fakeMouseUp]);
                AssertEqual("original source sentence", inputBox.Text, "Re-clicking an already-selected history card must restore it again");

                // Quick star filter button in History drawer filters to starred records & updates badge
                var setDrawerOpen = typeof(MainWindow).GetMethod("SetHistoryDrawerOpen", BindingFlags.NonPublic | BindingFlags.Instance)!;
                setDrawerOpen.Invoke(mainWin, [true]);
                var starFilterBtn = (System.Windows.Controls.Primitives.ToggleButton)mainWin.FindName("HistoryStarFilterButton");
                var historyBadgeText = (TextBlock)mainWin.FindName("HistoryCountBadgeText");
                var historySearchBox = (TextBox)mainWin.FindName("HistorySearchTextBox");
                var historyEmptyText = (TextBlock)mainWin.FindName("HistoryEmptyText");
                var tabTextBtn = (System.Windows.Controls.Primitives.ToggleButton)mainWin.FindName("HistoryTabTextButton");
                var tabRecBtn = (System.Windows.Controls.Primitives.ToggleButton)mainWin.FindName("HistoryTabRecordingsButton");
                AssertEqual("★ 1", starFilterBtn.Content?.ToString(), "HistoryStarFilterButton should show starred count");
                AssertEqual(2, historyList.Items.Count, "All history items should be shown before activating star filter");
                starFilterBtn.IsChecked = true;
                starFilterBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, starFilterBtn));
                AssertEqual(1, historyList.Items.Count, "Activating star filter must show only starred history entries");
                AssertEqual("★ 1", historyBadgeText.Text, "HistoryCountBadgeText should show starred match count when filtered");

                // Star filter + non-matching search displays starred-specific empty state
                historySearchBox.Text = "no-such-starred-token";
                AssertEqual(0, historyList.Items.Count, "Star filter + unmatched search must return 0 items");
                AssertEqual(L.Format("Main.HistoryStarredNoMatch", "no-such-starred-token"), historyEmptyText.Text,
                    "Empty state under star filter + search must clarify searching starred records");
                historySearchBox.Text = string.Empty;

                // Switching to Recordings tab hides star filter button; switching back restores it
                tabRecBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, tabRecBtn));
                AssertEqual(Visibility.Collapsed, starFilterBtn.Visibility, "Star filter button must hide on Recordings tab");
                tabTextBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, tabTextBtn));
                AssertEqual(Visibility.Visible, starFilterBtn.Visibility, "Star filter button must reappear on Text tab");

                starFilterBtn.IsChecked = false;
                starFilterBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, starFilterBtn));
                AssertEqual(2, historyList.Items.Count, "Deactivating star filter must restore all history entries");
                setDrawerOpen.Invoke(mainWin, [false]);

                // IsInsideButton must safely handle non-Visual ContentElement sources (e.g. Run) without throwing
                var isInsideBtnMethod = typeof(MainWindow).GetMethod("IsInsideButton", BindingFlags.NonPublic | BindingFlags.Static)!;
                var runInBtn = new System.Windows.Documents.Run("★");
                var tbInBtn = new TextBlock(runInBtn);
                _ = new Button { Content = tbInBtn };
                AssertEqual(true, (bool)isInsideBtnMethod.Invoke(null, [runInBtn])!,
                    "IsInsideButton must traverse LogicalTree for ContentElement inside a Button without throwing");

                // End-to-end RunActionAsync when history.dat is locked: output preserved & status warns history save failed
                var mockPort = GetFreePort();
                using var mockServer = new HttpListener();
                mockServer.Prefixes.Add($"http://127.0.0.1:{mockPort}/");
                mockServer.Start();
                var mockTask = Task.Run(async () =>
                {
                    var ctx = await mockServer.GetContextAsync();
                    ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                    var payload = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"Polished OK\"}}]}\n\ndata: [DONE]\n\n");
                    await ctx.Response.OutputStream.WriteAsync(payload);
                    ctx.Response.Close();
                });

                try
                {
                    var lockedSettings = new AppSettings
                    {
                        BaseUrl = $"http://127.0.0.1:{mockPort}/v1",
                        ApiKey = "k",
                        Model = "m",
                        ProxyMode = ProxyMode.Direct,
                        UiLanguage = "en-US",
                        HistoryRetentionDays = 30,
                        PersistHistory = true
                    };
                    var lockedWin = new MainWindow(settingsSvc, histSvc, ai, updSvc, lockedSettings, actions);
                    ((TextBox)lockedWin.FindName("InputTextBox")).Text = "test input";

                    using (var fileLock = new FileStream(histSvc.HistoryFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        var runMethod = typeof(MainWindow).GetMethod("RunActionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                        var runTask = (Task)runMethod.Invoke(lockedWin, [actions[0]])!;
                        while (!runTask.IsCompleted)
                        {
                            PumpDispatcher();
                            Thread.Sleep(15);
                        }
                        runTask.GetAwaiter().GetResult();
                    }

                    var lockedOut = ((TextBox)lockedWin.FindName("PlainOutputTextBox")).Text;
                    var lockedStatus = ((TextBlock)lockedWin.FindName("StatusTextBlock")).Text;
                    AssertEqual("Polished OK", lockedOut, "Generated output must be preserved even if history save fails");
                    AssertTrue(lockedStatus.Contains("history save failed", StringComparison.OrdinalIgnoreCase),
                        "Status bar must warn when history persistence fails, got: " + lockedStatus);

                    lockedWin.PrepareForExit();
                    lockedWin.Close();
                }
                finally
                {
                    mockServer.Stop();
                    mockTask.Wait(TimeSpan.FromSeconds(3));
                }

                // ImageAttachmentService: background MTA LoadFromFileAsync, oversized auto-resize (>2048px),
                // decompression-bomb pixel limit check, corrupt & unsupported rejection
                var smallPngPath = Path.Combine(tempDir, "sample.png");
                var bigPngPath = Path.Combine(tempDir, "big_2400x1200.png");
                var badPngPath = Path.Combine(tempDir, "corrupt.png");
                var txtPath = Path.Combine(tempDir, "not_image.txt");
                SaveTestPng(smallPngPath, 320, 180);
                SaveTestPng(bigPngPath, 2400, 1200);
                File.WriteAllText(badPngPath, "not-a-valid-png");
                File.WriteAllText(txtPath, "plain text");

                // Load on real background MTA thread (LoadFromFileAsync) and ensure frozen thumbnail works on WPF UI thread
                var loadedSmall = ImageAttachmentService.LoadFromFileAsync(smallPngPath, isEnglish: true).GetAwaiter().GetResult();
                AssertTrue(loadedSmall.Success && loadedSmall.Image is not null && loadedSmall.Thumbnail is not null,
                    "Valid PNG should load cleanly on background thread: " + loadedSmall.ErrorMessage);
                AssertTrue(loadedSmall.Thumbnail!.IsFrozen, "Thumbnail must be frozen for safe cross-thread UI binding");
                AssertEqual("image/png", loadedSmall.Image!.MimeType);
                AssertEqual(320, loadedSmall.Image.Width);
                AssertEqual(180, loadedSmall.Image.Height);
                // Ensure source file is not locked
                File.Delete(smallPngPath);

                var loadedBig = ImageAttachmentService.LoadFromFileAsync(bigPngPath, isEnglish: true).GetAwaiter().GetResult();
                AssertTrue(loadedBig.Success && loadedBig.Image is not null && loadedBig.Thumbnail is not null,
                    "Oversized PNG should load and resize on background MTA thread: " + loadedBig.ErrorMessage);
                AssertEqual(2048, loadedBig.Image!.Width, "Longest side should resize down to 2048px");
                AssertEqual(1024, loadedBig.Image.Height, "Aspect ratio should be preserved");

                // Decompression-bomb pixel dimension guard
                AssertTrue(ImageAttachmentService.ValidatePixelDimensions(12000, 9000, isEnglish: true) is not null,
                    "108 MP image must be rejected before full decode");
                AssertTrue(ImageAttachmentService.ValidatePixelDimensions(20000, 100, isEnglish: true) is not null,
                    "Single side >16384px must be rejected");
                AssertTrue(ImageAttachmentService.ValidatePixelDimensions(3840, 2160, isEnglish: true) is null,
                    "Standard 4K screenshot must be accepted");

                AssertTrue(!ImageAttachmentService.LoadFromFile(badPngPath, isEnglish: true).Success, "Corrupt PNG must fail cleanly");
                AssertTrue(!ImageAttachmentService.LoadFromFile(txtPath, isEnglish: true).Success, "Unsupported .txt must fail cleanly");

                // MainWindow Input Card layout at MinWidth=560 in English (no clipped buttons)
                mainRoot.Measure(new Size(560, 480));
                mainRoot.Arrange(new Rect(0, 0, 560, 480));
                mainRoot.UpdateLayout();
                var uploadBtn = (Button)mainWin.FindName("UploadFileButton");
                var pasteBtn = (Button)mainWin.FindName("PasteInputButton");
                var clearBtn = (Button)mainWin.FindName("ClearInputButton");
                AssertTrue(mainWin.FindName("UploadImageButton") is null, "Legacy UploadImageButton must be replaced by UploadFileButton");
                AssertTrue(mainWin.FindName("PasteImageButton") is null, "Legacy PasteImageButton must be merged into PasteInputButton");
                AssertTrue(uploadBtn.ActualWidth > 45 && pasteBtn.ActualWidth > 40 && clearBtn.ActualWidth > 40,
                    $"Input header buttons must stay readable at MinWidth=560 (got {uploadBtn.ActualWidth:F0}/{pasteBtn.ActualWidth:F0}/{clearBtn.ActualWidth:F0})");

                // MainWindow Image OCR -> Vision-Unsupported Banner -> Vision Success -> History & UseAsInput
                var visionPort = GetFreePort();
                using var visionServer = new HttpListener();
                visionServer.Prefixes.Add($"http://127.0.0.1:{visionPort}/");
                visionServer.Start();
                var visionReqIndex = 0;
                var capturedVisionBodies = new List<string>();
                var visionTask = Task.Run(async () =>
                {
                    for (var i = 0; i < 2; i++)
                    {
                        var ctx = await visionServer.GetContextAsync();
                        using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        var reqBody = await sr.ReadToEndAsync();
                        lock (capturedVisionBodies)
                        {
                            capturedVisionBodies.Add(reqBody);
                        }

                        if (Interlocked.Increment(ref visionReqIndex) == 1)
                        {
                            ctx.Response.StatusCode = 400;
                            ctx.Response.ContentType = "application/json";
                            var err = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"Model 'text-only-llm' does not support image input.\"}}");
                            await ctx.Response.OutputStream.WriteAsync(err);
                            ctx.Response.Close();
                        }
                        else
                        {
                            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                            var ok = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"Recognized Invoice #42\"}}]}\n\ndata: [DONE]\n\n");
                            await ctx.Response.OutputStream.WriteAsync(ok);
                            ctx.Response.Close();
                        }
                    }
                });

                try
                {
                    var visionSettings = new AppSettings
                    {
                        BaseUrl = $"http://127.0.0.1:{visionPort}/v1",
                        ApiKey = "k",
                        Model = "text-only-llm",
                        ProxyMode = ProxyMode.Direct,
                        UiLanguage = "en-US",
                        HistoryRetentionDays = 30,
                        PersistHistory = false
                    };
                    var visionWin = new MainWindow(settingsSvc, histSvc, ai, updSvc, visionSettings, actions);
                    visionWin.SetAttachedImage(loadedSmall.Image!, loadedSmall.Thumbnail);

                    var attachBar = (Border)visionWin.FindName("ImageAttachmentBorder");
                    var visionBanner = (Border)visionWin.FindName("VisionWarningBanner");
                    var visionDetail = (TextBlock)visionWin.FindName("VisionWarningDetailText");
                    AssertEqual(Visibility.Visible, attachBar.Visibility, "ImageAttachmentBorder must show when image is attached");

                    var runMethod = typeof(MainWindow).GetMethod("RunActionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var ocrAction = TextAction.CreateImageOcrAction(isEnglish: true);

                    // 1st call: model does not support vision -> shows VisionWarningBanner with model name
                    var failTask = (Task)runMethod.Invoke(visionWin, [ocrAction])!;
                    while (!failTask.IsCompleted) { PumpDispatcher(); Thread.Sleep(15); }
                    failTask.GetAwaiter().GetResult();

                    AssertEqual(Visibility.Visible, visionBanner.Visibility, "VisionWarningBanner must appear when model rejects image input");
                    AssertTrue(visionDetail.Text.Contains("text-only-llm", StringComparison.Ordinal),
                        "VisionWarningBanner must name the current model: " + visionDetail.Text);

                    // 2nd call: vision-capable model succeeds -> banner hides, text recognized, history stores lightweight tag (no base64)
                    var okTask = (Task)runMethod.Invoke(visionWin, [ocrAction])!;
                    while (!okTask.IsCompleted) { PumpDispatcher(); Thread.Sleep(15); }
                    okTask.GetAwaiter().GetResult();

                    AssertEqual(2, capturedVisionBodies.Count, "Mock server should have received both multimodal requests");
                    AssertTrue(capturedVisionBodies.All(b => b.Contains("\"image_url\"", StringComparison.Ordinal)),
                        "All multimodal requests must include image_url");
                    AssertEqual(Visibility.Collapsed, visionBanner.Visibility, "VisionWarningBanner must hide on successful OCR");
                    AssertEqual("Recognized Invoice #42", ((TextBox)visionWin.FindName("PlainOutputTextBox")).Text);
                    var latestHist = histSvc.GetAll()[0];
                    AssertTrue(latestHist.InputText.Contains("[Image: sample.png]", StringComparison.Ordinal),
                        "History should store lightweight image label, got: " + latestHist.InputText);
                    AssertTrue(!latestHist.InputText.Contains("data:image/", StringComparison.Ordinal),
                        "History must never store base64 image data");

                    // UseAsInput moves recognized text into InputTextBox and clears attached image
                    var useAsInputMethod = typeof(MainWindow).GetMethod("UseAsInputButton_Click", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    useAsInputMethod.Invoke(visionWin, [visionWin.FindName("UseAsInputButton"), new RoutedEventArgs()]);
                    AssertEqual(Visibility.Collapsed, attachBar.Visibility, "UseAsInput must clear attached image");
                    AssertEqual("Recognized Invoice #42", ((TextBox)visionWin.FindName("InputTextBox")).Text);

                    visionWin.PrepareForExit();
                    visionWin.Close();
                }
                finally
                {
                    visionServer.Stop();
                    visionTask.Wait(TimeSpan.FromSeconds(3));
                }

                // Per-Provider OCR & STT SettingsWindow UI switching (PasswordBox + VisibleTextBox + disk persistence)
                {
                    var ppDir = Path.Combine(tempDir, "per-provider-ui");
                    var ppSvc = new SettingsService(ppDir);
                    var seed = new AppSettings
                    {
                        BaseUrl = "https://api.openai.com/v1",
                        ApiKey = "main-key",
                        Model = "gpt-4o-mini",
                        OcrProvider = OcrProvider.Mistral,
                        OcrBaseUrl = AppSettings.MistralBaseUrl,
                        OcrApiKey = "ocr-mistral-ui-111",
                        OcrModel = "mistral-ocr-latest",
                        SttProvider = SttProvider.Deepgram,
                        SttBaseUrl = AppSettings.DeepgramBaseUrl,
                        SttApiKey = "stt-deepgram-ui-111",
                        SttModel = "nova-3"
                    };
                    ppSvc.SaveSettings(seed);
                    var ppLoaded = ppSvc.LoadSettings();

                    var ppWin = new SettingsWindow(ppLoaded, actions, ai, updSvc, histSvc, "1.0.10");
                    var ocrCombo = (ComboBox)ppWin.FindName("OcrProviderComboBox");
                    var ocrPwd = (PasswordBox)ppWin.FindName("OcrApiKeyPasswordBox");
                    var ocrVis = (TextBox)ppWin.FindName("OcrApiKeyVisibleTextBox");
                    var ocrUrl = (TextBox)ppWin.FindName("OcrBaseUrlTextBox");
                    var sttCombo = (ComboBox)ppWin.FindName("SttProviderComboBox");
                    var sttPwd = (PasswordBox)ppWin.FindName("SttApiKeyPasswordBox");
                    var sttVis = (TextBox)ppWin.FindName("SttApiKeyVisibleTextBox");
                    var sttUrl = (TextBox)ppWin.FindName("SttBaseUrlTextBox");

                    AssertEqual(1, ocrCombo.SelectedIndex);
                    AssertEqual("ocr-mistral-ui-111", ocrPwd.Password);
                    AssertEqual("ocr-mistral-ui-111", ocrVis.Text);

                    // Switch OCR -> OpenRouter (index 2): unconfigured -> empty API key
                    ocrCombo.SelectedIndex = 2;
                    AssertEqual(string.Empty, ocrPwd.Password, "Unconfigured OpenRouter OCR must show empty PasswordBox");
                    AssertEqual(string.Empty, ocrVis.Text, "Unconfigured OpenRouter OCR must show empty visible TextBox");
                    AssertEqual(AppSettings.OpenRouterBaseUrl, ocrUrl.Text);
                    ocrPwd.Password = "ocr-openrouter-ui-222";

                    // Switch OCR -> SameAsCurrent (0) -> Mistral (1) -> OpenRouter (2) -> RapidOcrLocal (3) -> Custom (4)
                    ocrCombo.SelectedIndex = 0;
                    ocrCombo.SelectedIndex = 1;
                    AssertEqual("ocr-mistral-ui-111", ocrPwd.Password, "Mistral OCR key must restore after switching via SameAsCurrent");
                    ocrCombo.SelectedIndex = 2;
                    AssertEqual("ocr-openrouter-ui-222", ocrPwd.Password, "OpenRouter OCR key must restore on switch");
                    ocrCombo.SelectedIndex = 3;
                    AssertEqual(L.Get("Settings.OcrProviderRapidOcr"), ocrCombo.SelectedItem as string, "OCR index 3 must map to RapidOcrLocal");
                    ocrCombo.SelectedIndex = 4;
                    AssertEqual(string.Empty, ocrPwd.Password, "Unconfigured Custom OCR must show empty key");
                    ocrUrl.Text = "https://ocr.internal.example/v1";
                    ocrPwd.Password = "ocr-custom-ui-333";

                    // STT switching: Deepgram (0) -> Mistral (1) -> Xai (2) -> OpenRouter (3) -> Custom (4)
                    AssertEqual(0, sttCombo.SelectedIndex);
                    AssertEqual("stt-deepgram-ui-111", sttPwd.Password);
                    sttCombo.SelectedIndex = 1;
                    AssertEqual(string.Empty, sttPwd.Password, "Unconfigured Mistral STT must show empty key");
                    AssertEqual(AppSettings.MistralBaseUrl, sttUrl.Text);
                    sttPwd.Password = "stt-mistral-ui-222";
                    sttCombo.SelectedIndex = 2;
                    AssertEqual(string.Empty, sttPwd.Password, "Unconfigured xAI STT must show empty key");
                    sttPwd.Password = "stt-xai-ui-333";
                    sttCombo.SelectedIndex = 3;
                    AssertEqual(string.Empty, sttPwd.Password, "Unconfigured OpenRouter STT must show empty key");
                    sttPwd.Password = "stt-openrouter-ui-444";
                    sttCombo.SelectedIndex = 4; // Custom
                    AssertEqual(L.Get("Settings.SttProviderCustom"), sttCombo.SelectedItem as string, "STT index 4 must map to Custom");
                    AssertEqual(AppSettings.DefaultOpenAiBaseUrl, sttUrl.Text, "Unconfigured Custom STT must show default OpenAI-compatible Base URL");
                    AssertEqual(string.Empty, sttPwd.Password, "Unconfigured Custom STT must show empty key");
                    sttCombo.SelectedIndex = 0;
                    AssertEqual("stt-deepgram-ui-111", sttPwd.Password, "Deepgram STT key must restore on switch");
                    sttCombo.SelectedIndex = 1;
                    AssertEqual("stt-mistral-ui-222", sttPwd.Password, "Mistral STT key must restore on switch");
                    sttCombo.SelectedIndex = 2;
                    AssertEqual("stt-xai-ui-333", sttPwd.Password, "xAI STT key must restore on switch");
                    sttCombo.SelectedIndex = 2;

                    var buildMethod = typeof(SettingsWindow).GetMethod("BuildSettingsFromControls", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var built = (AppSettings)buildMethod.Invoke(ppWin, null)!;
                    AssertEqual(string.Empty, built.EncryptedOcrApiKey, "BuildSettingsFromControls must clear stale EncryptedOcrApiKey");
                    AssertEqual(string.Empty, built.EncryptedSttApiKey, "BuildSettingsFromControls must clear stale EncryptedSttApiKey");
                    ppSvc.SaveSettings(built);

                    var verified = ppSvc.LoadSettings();
                    AssertEqual("ocr-mistral-ui-111", verified.GetOcrProviderConfig(OcrProvider.Mistral).ApiKey);
                    AssertEqual("ocr-openrouter-ui-222", verified.GetOcrProviderConfig(OcrProvider.OpenRouter).ApiKey);
                    AssertEqual("ocr-custom-ui-333", verified.GetOcrProviderConfig(OcrProvider.Custom).ApiKey);
                    AssertEqual("stt-deepgram-ui-111", verified.GetSttProviderConfig(SttProvider.Deepgram).ApiKey);
                    AssertEqual("stt-mistral-ui-222", verified.GetSttProviderConfig(SttProvider.Mistral).ApiKey);
                    AssertEqual("stt-xai-ui-333", verified.GetSttProviderConfig(SttProvider.Xai).ApiKey);
                    AssertEqual("stt-openrouter-ui-444", verified.GetSttProviderConfig(SttProvider.OpenRouter).ApiKey);
                    AssertEqual(string.Empty, verified.GetSttProviderConfig(SttProvider.Custom).ApiKey);

                    var sttSplitCheck = (CheckBox)ppWin.FindName("SttLocalChannelSplitCheckBox");
                    var sttBleedCheck = (CheckBox)ppWin.FindName("SttSuppressBleedCheckBox");
                    sttCombo.SelectedIndex = 0; // Deepgram
                    AssertEqual(Visibility.Collapsed, sttSplitCheck.Visibility, "Local channel split checkbox should hide for Deepgram");
                    AssertEqual(Visibility.Visible, sttBleedCheck.Visibility, "Bleed suppression checkbox should remain visible for Deepgram");
                    sttCombo.SelectedIndex = 1; // Mistral
                    AssertEqual(Visibility.Visible, sttSplitCheck.Visibility, "Local channel split checkbox should show for Mistral");

                    ppWin.Close();

                    // MainWindow must keep RecordMeetingButton enabled while an audio attachment is present,
                    // and place RecordingBannerBorder outside InputCardBorder at the top of the window
                    var dummyWav = Path.Combine(tempDir, "attached-guard.wav");
                    using (var w = new NAudio.Wave.WaveFileWriter(dummyWav, new NAudio.Wave.WaveFormat(16000, 16, 2)))
                    {
                        w.Write(new byte[1600 * 4], 0, 1600 * 4);
                    }
                    var setAudioMethod = typeof(MainWindow).GetMethod("SetAttachedAudio", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var clearAudioMethod = typeof(MainWindow).GetMethod("ClearAttachedAudio", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var recBtn = (Button)mainWin.FindName("RecordMeetingButton");
                    var recBanner = (Border)mainWin.FindName("RecordingBannerBorder");
                    var inputCard = (Border)mainWin.FindName("InputCardBorder");

                    AssertTrue(!recBanner.IsDescendantOf(inputCard), "RecordingBannerBorder must live outside InputCardBorder");
                    AssertEqual(2, Grid.GetRow(recBanner), "RecordingBannerBorder must be placed in top banner row above main workspace");
                    AssertTrue(recBtn.IsEnabled, "RecordMeetingButton should be enabled before attaching audio");
                    setAudioMethod.Invoke(mainWin, [new AudioAttachment(dummyWav, "Meeting.wav", TimeSpan.FromSeconds(2), 6444, 2, false)]);
                    AssertTrue(recBtn.IsEnabled, "RecordMeetingButton must remain enabled while an audio attachment is present");
                    clearAudioMethod.Invoke(mainWin, null);
                    AssertTrue(recBtn.IsEnabled, "RecordMeetingButton must remain enabled after removing attached audio");

                    // Meeting Recordings History Tab UI: unlimited persistence, restore, audio preserved on ClearAttachedAudio & text history switch
                    var recHistoryDir = Path.Combine(tempDir, "rec-ui-test");
                    using var recHistorySvc = new RecordingHistoryService(recHistoryDir);
                    recHistorySvc.Load();
                    var srcRecWav = Path.Combine(tempDir, "meeting-src.wav");
                    File.Copy(dummyWav, srcRecWav, overwrite: true);
                    var (savedOk, savedRec) = recHistorySvc.SaveRecordedFileAsync(
                        srcRecWav, "Q4 Architecture Review", TimeSpan.FromSeconds(125), 2, isDualRoleStereo: true)
                        .GetAwaiter().GetResult();
                    AssertTrue(savedOk.Success && savedRec is not null, "SaveRecordedFileAsync should succeed");
                    recHistorySvc.UpdateContentAsync(savedRec!.Id, "[Me]: Let's ship v1.0.13.", "Summary: Ship v1.0.13", "Summarize", "gpt-4o-mini")
                        .GetAwaiter().GetResult();

                    var recWin = new MainWindow(settingsSvc, histSvc, ai, updSvc, settings, actions, recHistorySvc);
                    recWin.SwitchHistoryTab(1);
                    var recListBox = (ListBox)recWin.FindName("RecordingsListBox");
                    var histListBox = (ListBox)recWin.FindName("HistoryListBox");
                    AssertEqual(Visibility.Visible, recListBox.Visibility, "RecordingsListBox must be visible on Recordings tab");
                    AssertEqual(Visibility.Collapsed, histListBox.Visibility, "HistoryListBox must be hidden on Recordings tab");
                    AssertEqual(1, recListBox.Items.Count, "RecordingsListBox must show the saved meeting recording");

                    recWin.RestoreRecordingEntry(savedRec);
                    var recWinBtn = (Button)recWin.FindName("RecordMeetingButton");
                    var renameAudioBtn = (Button)recWin.FindName("RenameAudioButton");
                    var audioBar = (Border)recWin.FindName("AudioAttachmentBorder");
                    var attachedAudioName = (TextBlock)recWin.FindName("AttachedAudioNameText");
                    AssertTrue(recWinBtn.IsEnabled, "RecordMeetingButton must remain enabled after restoring a meeting recording");
                    AssertTrue(recWin.FindName("RemoveAudioButton") is null, "Audio attachment bar must not include a separate remove (X) button");
                    AssertEqual(Visibility.Visible, audioBar.Visibility, "AudioAttachmentBorder must appear for restored recording");
                    AssertEqual(Visibility.Visible, renameAudioBtn.Visibility, "RenameAudioButton must appear for persisted recordings");
                    AssertEqual("Q4 Architecture Review", attachedAudioName.Text);

                    // Selecting a text history entry must clear the attached recording bar from the input box
                    var restoreHistoryMethod = typeof(MainWindow).GetMethod("RestoreHistoryEntry", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var textEntry = new HistoryEntry
                    {
                        Id = "txt-history-1",
                        ActionName = "Summarize",
                        InputText = "plain text source",
                        OutputText = "plain text output",
                        TimestampUtc = DateTimeOffset.UtcNow
                    };
                    restoreHistoryMethod.Invoke(recWin, [textEntry]);
                    AssertEqual(Visibility.Collapsed, audioBar.Visibility, "Selecting a text history entry must clear the attached recording bar");
                    AssertEqual(Visibility.Collapsed, renameAudioBtn.Visibility, "RenameAudioButton must hide after switching to text history");

                    var savedAudioDiskPath = recHistorySvc.ResolveAudioPath(savedRec);
                    AssertTrue(File.Exists(savedAudioDiskPath), "Persisted recording audio file must exist on disk");
                    recWin.RestoreRecordingEntry(savedRec);
                    recWin.ClearAttachedAudio();
                    AssertTrue(File.Exists(savedAudioDiskPath), "Clearing attachment from input bar must NOT delete persisted recording audio");
                    AssertEqual(Visibility.Collapsed, renameAudioBtn.Visibility, "RenameAudioButton must hide when attachment cleared");

                    recWin.PrepareForExit();
                    recWin.Close();
                    AssertTrue(File.Exists(savedAudioDiskPath), "Exiting MainWindow must NOT delete persisted recording audio");
                }

                mainWin.PrepareForExit();
                mainWin.Close();
                histSvc.Dispose();
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }));

        // 12. UpdateService Security, Check, 403 Fallback (?query), Stalled Timeout & Strict SHA256
        await RunTest("UpdateService Check, Security, 403 Fallback & Strict SHA256", async () =>
        {
            AssertTrue(UpdateService.IsNewerVersion("v1.0.3", "1.0.2"), "v1.0.3 > 1.0.2");
            AssertTrue(!UpdateService.IsNewerVersion("v1.0.2", "1.0.2"), "equal versions should not be newer");
            AssertTrue(!UpdateService.IsNewerVersion("v1.0.1", "1.0.2"), "older version should not be newer");
            AssertTrue(UpdateService.IsNewerVersion("v2.0.0", "1.9.9"), "v2.0.0 > 1.9.9");

            // Security helpers
            AssertTrue(UpdateService.IsSafeAssetFileName("TrayText-v1.0.3-win-x64-lite.exe"), "Normal filename valid");
            AssertTrue(!UpdateService.IsSafeAssetFileName(@"..\..\evil.exe"), "Path traversal must be rejected");
            AssertTrue(!UpdateService.IsSafeAssetFileName(@"C:\Windows\evil.exe"), "Rooted path must be rejected");
            AssertTrue(!UpdateService.IsSafeAssetFileName("sub/file.exe"), "Slash in filename must be rejected");
            AssertTrue(UpdateService.IsSafeWebUrl("https://github.com/wwyywzh/TrayText"), "HTTPS URL valid");
            AssertTrue(!UpdateService.IsSafeWebUrl("file:///C:/Windows/System32/calc.exe"), "file:// URL must be rejected");
            AssertTrue(!UpdateService.IsSafeWebUrl("ms-msdt:/id"), "Non-HTTP(S) URI must be rejected");

            var sampleBytes = Encoding.UTF8.GetBytes("TrayText-Fake-Binary-Payload-v1.1.0");
            var goodHash = Convert.ToHexString(SHA256.HashData(sampleBytes));
            var badHash = new string('0', 64);

            AssertEqual(goodHash, UpdateService.ParseExpectedSha256(
                $"{goodHash}  TrayText-v1.1.0-win-x64-lite.exe\n{badHash}  other.zip",
                "TrayText-v1.1.0-win-x64-lite.exe"));

            var port = GetFreePort();
            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            using var cts = new CancellationTokenSource();
            var returnRateLimit = false;
            var checksumMode = "good"; // good | bad | error500

            var serverTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await server.GetContextAsync(); }
                    catch { break; }

                    var path = ctx.Request.Url!.AbsolutePath;
                    if (path == "/api/latest")
                    {
                        if (returnRateLimit)
                        {
                            ctx.Response.StatusCode = 403;
                            ctx.Response.Close();
                            continue;
                        }

                        var json = $$"""
                        {
                          "tag_name": "v1.1.0",
                          "html_url": "http://127.0.0.1:{{port}}/releases/tag/v1.1.0",
                          "body": "## Release v1.1.0\n- Test note",
                          "assets": [
                            {"name": "TrayText-v1.1.0-win-x64-lite.exe", "browser_download_url": "http://127.0.0.1:{{port}}/files/lite.exe", "size": {{sampleBytes.Length}}},
                            {"name": "SHA256SUMS.txt", "browser_download_url": "http://127.0.0.1:{{port}}/files/SHA256SUMS.txt", "size": 120}
                          ]
                        }
                        """;
                        var b = Encoding.UTF8.GetBytes(json);
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(b);
                        ctx.Response.Close();
                    }
                    else if (path == "/releases/latest")
                    {
                        ctx.Response.StatusCode = 302;
                        ctx.Response.RedirectLocation = $"http://127.0.0.1:{port}/releases/tag/v1.2.0?ref=corp_proxy";
                        ctx.Response.Close();
                    }
                    else if (path == "/releases/tag/v1.2.0")
                    {
                        ctx.Response.StatusCode = 200;
                        ctx.Response.Close();
                    }
                    else if (path == "/files/SHA256SUMS.txt")
                    {
                        if (checksumMode == "error500")
                        {
                            ctx.Response.StatusCode = 500;
                            ctx.Response.Close();
                            continue;
                        }

                        var h = checksumMode == "bad" ? badHash : goodHash;
                        var b = Encoding.UTF8.GetBytes($"{h}  TrayText-v1.1.0-win-x64-lite.exe\n");
                        await ctx.Response.OutputStream.WriteAsync(b);
                        ctx.Response.Close();
                    }
                    else if (path == "/files/lite.exe")
                    {
                        ctx.Response.ContentLength64 = sampleBytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(sampleBytes);
                        ctx.Response.Close();
                    }
                }
            });

            var downloadDir = Path.Combine(Path.GetTempPath(), "TrayTextUpdateTest_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var svc = new UpdateService();
                var settings = new AppSettings { ProxyMode = ProxyMode.Direct, UiLanguage = "en-US" };

                // Case A: Normal API check + verified download
                var check = await svc.CheckForUpdatesAsync(
                    settings, "1.0.2", CancellationToken.None,
                    $"http://127.0.0.1:{port}/api/latest",
                    $"http://127.0.0.1:{port}/releases/latest");
                AssertTrue(check.Success && check.HasUpdate, "API check should find v1.1.0");
                AssertEqual("1.1.0", check.LatestVersion);

                var asset = UpdateService.SelectPreferredAsset(check.Assets, preferStandalone: false);
                AssertTrue(asset is not null, "Lite asset should be selected");

                var dlOk = await svc.DownloadAndVerifyAsync(settings, check, asset!, downloadDir, null, CancellationToken.None);
                AssertTrue(dlOk.Success && dlOk.ChecksumVerified, "Valid checksum download should succeed: " + dlOk.Message);
                AssertTrue(File.Exists(dlOk.LocalFilePath!), "Downloaded file must exist");

                // Case B: Tampered checksum must fail and leave no .downloading file behind
                checksumMode = "bad";
                var dlBad = await svc.DownloadAndVerifyAsync(settings, check, asset!, downloadDir, null, CancellationToken.None);
                AssertTrue(!dlBad.Success, "Tampered checksum download must fail");
                AssertEqual(0, Directory.GetFiles(downloadDir, "*.downloading").Length, "Temp .downloading file must be cleaned up");

                // Case C: SHA256SUMS.txt HTTP 500 must fail strictly (no silent downgrade)
                checksumMode = "error500";
                var dlNoSum = await svc.DownloadAndVerifyAsync(settings, check, asset!, downloadDir, null, CancellationToken.None);
                AssertTrue(!dlNoSum.Success, "Failed SHA256SUMS.txt fetch must not silently succeed");

                // Case D: Unsafe path traversal asset name must be rejected
                var evilAsset = new UpdateReleaseAsset(@"..\..\evil.exe", $"http://127.0.0.1:{port}/files/lite.exe", 10);
                var dlEvil = await svc.DownloadAndVerifyAsync(settings, check, evilAsset, downloadDir, null, CancellationToken.None);
                AssertTrue(!dlEvil.Success, "Path traversal asset name must be rejected");

                // Case E: API 403 rate limit falls back cleanly and strips ?ref=corp_proxy
                returnRateLimit = true;
                var checkFallback = await svc.CheckForUpdatesAsync(
                    settings, "1.0.2", CancellationToken.None,
                    $"http://127.0.0.1:{port}/api/latest",
                    $"http://127.0.0.1:{port}/releases/latest");
                AssertTrue(checkFallback.Success && checkFallback.HasUpdate, "403 redirect fallback should find v1.2.0");
                AssertEqual("1.2.0", checkFallback.LatestVersion);
                AssertTrue(!checkFallback.ReleaseUrl.Contains('?'), "Fallback release URL should not contain query params");

                // Case F: Stalled download stream enforces idle timeout and cleans up temp file
                var stallPort = GetFreePort();
                using var stallListener = new TcpListener(IPAddress.Loopback, stallPort);
                stallListener.Start();
                var stallTask = Task.Run(async () =>
                {
                    using var tcp = await stallListener.AcceptTcpClientAsync();
                    await using var s = tcp.GetStream();
                    var buf = new byte[4096];
                    _ = await s.ReadAsync(buf);
                    await s.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100000\r\n\r\npartial"));
                    await s.FlushAsync();
                    await Task.Delay(900);
                });
                try
                {
                    var stallSvc = new UpdateService { DownloadIdleTimeoutOverride = TimeSpan.FromMilliseconds(200) };
                    var stallRelease = new UpdateCheckResult(true, true, "1.0.2", "1.3.0", $"http://127.0.0.1:{stallPort}", "", [], "");
                    var stallAsset = new UpdateReleaseAsset("TrayText-v1.3.0-win-x64-lite.exe", $"http://127.0.0.1:{stallPort}/bin.exe", 100000);
                    var dlStall = await stallSvc.DownloadAndVerifyAsync(settings, stallRelease, stallAsset, downloadDir, null, CancellationToken.None);
                    AssertTrue(!dlStall.Success && dlStall.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase),
                        "Stalled download should time out cleanly, got: " + dlStall.Message);
                    AssertEqual(0, Directory.GetFiles(downloadDir, "*.downloading").Length, "Stalled download must clean up temp file");
                }
                finally
                {
                    stallListener.Stop();
                    await stallTask;
                }
            }
            finally
            {
                cts.Cancel();
                server.Stop();
                await serverTask;
                if (Directory.Exists(downloadDir)) Directory.Delete(downloadDir, true);
            }
        });

        // 13. HistoryService Day-Based Retention (No Count Cap), Starring Exemption, Quick Filter, Async Serial DPAPI & Cleanup
        await RunTest("HistoryService Day Retention, Star Exemption, Filter & Async Serial DPAPI", async () =>
        {
            AssertEqual(0, AppSettings.ClampHistoryRetentionDays(-5));
            AssertEqual(0, AppSettings.ClampHistoryRetentionDays(0));
            AssertEqual(30, AppSettings.ClampHistoryRetentionDays(30));
            AssertEqual(365, AppSettings.ClampHistoryRetentionDays(365));
            AssertEqual(365, AppSettings.ClampHistoryRetentionDays(999), "History retention days must strictly cap at 365");

            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextHistTest_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var settingsSvc = new SettingsService(tempDir);
                var s = new AppSettings { HistoryRetentionDays = 999, PersistHistory = true, ThemeMode = AppThemeMode.Dark, FontSizePreset = AppFontSizePreset.ExtraLarge };
                settingsSvc.SaveSettings(s);
                var reloadedSettings = settingsSvc.LoadSettings();
                AssertEqual(365, reloadedSettings.HistoryRetentionDays, "SettingsService must clamp HistoryRetentionDays to 365");
                AssertEqual(AppThemeMode.Dark, reloadedSettings.ThemeMode);
                AssertEqual(AppFontSizePreset.ExtraLarge, reloadedSettings.FontSizePreset);
                AssertTrue(reloadedSettings.PersistHistory, "PersistHistory should persist");

                // Legacy settings migration edge cases
                File.WriteAllText(settingsSvc.SettingsFilePath, "{\"HistoryMaxCount\":0,\"PersistHistory\":true}");
                AssertEqual(0, settingsSvc.LoadSettings().HistoryRetentionDays, "Legacy HistoryMaxCount=0 should migrate to HistoryRetentionDays=0");
                File.WriteAllText(settingsSvc.SettingsFilePath, "{\"historymaxcount\":-5,\"PersistHistory\":true}");
                AssertEqual(0, settingsSvc.LoadSettings().HistoryRetentionDays, "Case-insensitive negative legacy HistoryMaxCount should migrate to 0");
                File.WriteAllText(settingsSvc.SettingsFilePath, "{\"HistoryMaxCount\":0.0,\"PersistHistory\":true}");
                AssertEqual(0, settingsSvc.LoadSettings().HistoryRetentionDays, "Floating zero legacy HistoryMaxCount should migrate to 0");
                File.WriteAllText(settingsSvc.SettingsFilePath, "{\"HistoryMaxCount\":0,\"HistoryRetentionDays\":14,\"PersistHistory\":true}");
                AssertEqual(14, settingsSvc.LoadSettings().HistoryRetentionDays, "Explicit HistoryRetentionDays must win over legacy HistoryMaxCount=0");
                File.WriteAllText(settingsSvc.SettingsFilePath, "{\"HistoryMaxCount\":\"bad\",\"PersistHistory\":true}");
                AssertEqual(AppSettings.DefaultHistoryRetentionDays, settingsSvc.LoadSettings().HistoryRetentionDays,
                    "Non-numeric legacy HistoryMaxCount should fall back to default 30 days");
                File.WriteAllText(settingsSvc.SettingsFilePath, "{\"HistoryMaxCount\":20,\"PersistHistory\":true}");
                AssertEqual(AppSettings.DefaultHistoryRetentionDays, settingsSvc.LoadSettings().HistoryRetentionDays,
                    "Legacy HistoryMaxCount>0 should default to 30-day retention");

                var fakeNow = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
                using var svc = new HistoryService(tempDir, () => fakeNow);

                // Unlimited count within retention window: add 35 recent records -> ALL 35 kept!
                for (var idx = 1; idx <= 35; idx++)
                {
                    var addRes = await svc.AddRecordAsync(new HistoryEntry
                    {
                        TimestampUtc = fakeNow.AddMinutes(-36 + idx),
                        ActionName = idx % 2 == 0 ? "Translate to Chinese" : "Polish English",
                        InputText = $"UniqueInputSecret_{idx}",
                        OutputText = $"UniqueOutputSecret_{idx}"
                    }, retentionDays: 30, persistHistory: true);
                    AssertTrue(addRes.Success, "AddRecordAsync should succeed: " + addRes.ErrorMessage);
                }

                AssertEqual(35, svc.Count, "HistoryService must NOT impose an entry-count cap within retention days");
                var all = svc.GetAll();
                AssertEqual("UniqueInputSecret_35", all[0].InputText, "Newest item should be first");
                AssertEqual("UniqueInputSecret_1", all[^1].InputText, "Oldest recent item should still be retained");

                // Add an old entry (120 days ago) as starred and another old entry (15 days ago) as unstarred
                var starredOldId = Guid.NewGuid().ToString("N");
                var addStarredOld = await svc.AddRecordAsync(new HistoryEntry
                {
                    Id = starredOldId,
                    TimestampUtc = fakeNow.AddDays(-120),
                    ActionName = "Summarize",
                    InputText = "Ancient starred meeting notes",
                    OutputText = "Key starred takeaways",
                    IsStarred = true
                }, retentionDays: 30, persistHistory: true);
                AssertTrue(addStarredOld.Success, "Starred entry older than retention window must be accepted");

                var midOldId = Guid.NewGuid().ToString("N");
                var addMidOld = await svc.AddRecordAsync(new HistoryEntry
                {
                    Id = midOldId,
                    TimestampUtc = fakeNow.AddDays(-15),
                    ActionName = "Polish English",
                    InputText = "Fifteen day old draft",
                    OutputText = "Fifteen day old result"
                }, retentionDays: 30, persistHistory: true);
                AssertTrue(addMidOld.Success, "15-day old entry should be accepted under 30-day retention");
                AssertEqual(37, svc.Count);
                AssertEqual(1, svc.StarredCount);
                var sortedBeforeReload = svc.GetAll();
                AssertEqual("UniqueInputSecret_35", sortedBeforeReload[0].InputText, "Newest item must remain first after adding older timestamps");
                AssertEqual(starredOldId, sortedBeforeReload[^1].Id, "120-day older entry must be inserted in descending TimestampUtc order");

                // Toggle star on #18 -> StarredCount becomes 2, then test Search with starredOnly
                var item18 = svc.Search("UniqueOutputSecret_18")[0];
                var starRes = await svc.ToggleStarAsync(item18.Id, persistHistory: true);
                AssertTrue(starRes.Success, "ToggleStarAsync should succeed");
                AssertEqual(2, svc.StarredCount, "StarredCount should reflect toggled item");

                var starredOnly = svc.Search(null, starredOnly: true);
                AssertEqual(2, starredOnly.Count, "Search(starredOnly: true) must return only starred records");
                var starredFiltered = svc.Search("UniqueOutputSecret_18", starredOnly: true);
                AssertEqual(1, starredFiltered.Count);
                AssertEqual("UniqueInputSecret_18", starredFiltered[0].InputText);
                AssertEqual(0, svc.Search("UniqueOutputSecret_19", starredOnly: true).Count,
                    "Unstarred item must be excluded when starredOnly=true");

                // Disk file must be DPAPI encrypted, NEVER plaintext
                AssertTrue(File.Exists(svc.HistoryFilePath), "Encrypted history.dat should exist");
                var rawDisk = File.ReadAllText(svc.HistoryFilePath);
                AssertTrue(rawDisk.StartsWith("dpapi:", StringComparison.Ordinal), "history.dat must be DPAPI-encrypted");
                AssertTrue(!rawDisk.Contains("UniqueInputSecret_35", StringComparison.Ordinal), "history.dat must not contain plaintext");

                // Reload in fresh instance with 30-day retention -> all 37 entries (including 120-day starred) survive
                using var svc2 = new HistoryService(tempDir, () => fakeNow);
                var loaded = svc2.Load(retentionDays: 30, persistHistory: true);
                AssertEqual(37, loaded.Count);
                AssertEqual(2, svc2.StarredCount);
                AssertTrue(loaded.Any(e => e.Id == starredOldId && e.IsStarred), "120-day starred record must survive Load(30)");

                // Unchanged ApplyRetentionAsync must skip redundant disk rewrite
                var writeTimeBefore = File.GetLastWriteTimeUtc(svc2.HistoryFilePath);
                await Task.Delay(30);
                var noopRetention = await svc2.ApplyRetentionAsync(retentionDays: 30, persistHistory: true);
                AssertTrue(noopRetention.Success, "No-op retention should succeed");
                AssertEqual(writeTimeBefore, File.GetLastWriteTimeUtc(svc2.HistoryFilePath),
                    "Unchanged ApplyRetentionAsync must skip redundant re-encryption/write");

                // Lower retention to 7 days -> 15-day unstarred entry pruned, 120-day starred entry EXEMPT!
                var trimRes = await svc2.ApplyRetentionAsync(retentionDays: 7, persistHistory: true);
                AssertTrue(trimRes.Success, "7-day retention trim should succeed");
                AssertEqual(36, svc2.Count, "15-day unstarred entry must be pruned while 35 recent + 1 ancient starred survive");
                AssertTrue(svc2.GetAll().Any(e => e.Id == starredOldId), "Starred record must remain exempt from 7-day expiration");
                AssertTrue(!svc2.GetAll().Any(e => e.Id == midOldId), "Expired unstarred record must be pruned");

                // Setting retentionDays = 0 clears unstarred entries immediately, while PRESERVING starred records!
                var zeroRes = await svc2.ApplyRetentionAsync(retentionDays: 0, persistHistory: true);
                AssertTrue(zeroRes.Success, "Retention=0 with starred entries should persist starred records cleanly");
                AssertEqual(2, svc2.Count, "Retention=0 must keep starred records and drop unstarred ones");
                AssertEqual(2, svc2.StarredCount);
                var addWhileZero = await svc2.AddRecordAsync(new HistoryEntry { InputText = "ignored", OutputText = "ignored" }, retentionDays: 0, persistHistory: true);
                AssertTrue(addWhileZero.Success, "AddRecordAsync while retentionDays=0 should succeed as no-op");
                AssertEqual(2, svc2.Count, "New unstarred entries must not be recorded when retentionDays=0");

                // Startup Load(retentionDays: 0) when starred entries exist must preserve starred records on disk!
                using (var svcZeroReload = new HistoryService(tempDir, () => fakeNow))
                {
                    var zeroLoaded = svcZeroReload.Load(retentionDays: 0, persistHistory: true);
                    AssertEqual(2, zeroLoaded.Count, "Startup Load(0) must keep starred entries");
                    AssertEqual(2, svcZeroReload.StarredCount, "Startup Load(0) must preserve StarredCount");
                    AssertTrue(File.Exists(svcZeroReload.HistoryFilePath), "history.dat must remain on disk while starred entries exist");
                }

                // Transient I/O lock during Load() must NOT silently wipe history.dat on subsequent writes!
                using (var loadLock = new FileStream(svc2.HistoryFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                using (var svcBlocked = new HistoryService(tempDir, () => fakeNow))
                {
                    var blockedLoaded = svcBlocked.Load(retentionDays: 30, persistHistory: true);
                    AssertEqual(0, blockedLoaded.Count, "Locked Load should return empty list without throwing");
                    AssertTrue(!string.IsNullOrWhiteSpace(svcBlocked.LastLoadWarning), "Locked Load must record LastLoadWarning");
                    var blockedAdd = await svcBlocked.AddRecordAsync(new HistoryEntry { TimestampUtc = fakeNow, InputText = "x", OutputText = "y" }, 30, true);
                    AssertTrue(!blockedAdd.Success, "AddRecordAsync after locked Load must refuse to overwrite history.dat");
                    var blockedApply = await svcBlocked.ApplyRetentionAsync(30, true);
                    AssertTrue(!blockedApply.Success, "ApplyRetentionAsync after locked Load must refuse to overwrite/delete history.dat");
                }

                // Once unlocked, fresh Load() recovers all starred records intact!
                using (var svcRecovered = new HistoryService(tempDir, () => fakeNow))
                {
                    var recovered = svcRecovered.Load(retentionDays: 30, persistHistory: true);
                    AssertEqual(2, recovered.Count, "History file must remain completely intact after transient locked Load");
                    AssertTrue(string.IsNullOrWhiteSpace(svcRecovered.LastLoadWarning), "Successful Load must clear LastLoadWarning");
                }

                // Locked history.dat during ToggleStarAsync / SetStarredAsync must NOT diverge memory from disk!
                using (var starLock = new FileStream(svc2.HistoryFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var lockedToggle = await svc2.ToggleStarAsync(starredOldId, persistHistory: true);
                    AssertTrue(!lockedToggle.Success, "ToggleStarAsync must fail when history.dat is locked");
                    AssertEqual(2, svc2.StarredCount, "In-memory StarredCount must stay unchanged when ToggleStarAsync disk write fails");
                    var lockedSet = await svc2.SetStarredAsync(starredOldId, false, persistHistory: true);
                    AssertTrue(!lockedSet.Success, "SetStarredAsync must fail when history.dat is locked");
                    AssertEqual(2, svc2.StarredCount, "In-memory StarredCount must stay unchanged when SetStarredAsync disk write fails");
                }

                // Unstar both entries -> then retentionDays = 0 removes disk file cleanly when unlocked
                var unstar1 = await svc2.SetStarredAsync(starredOldId, false, persistHistory: true);
                var unstar2 = await svc2.SetStarredAsync(item18.Id, false, persistHistory: true);
                AssertTrue(unstar1.Success && unstar2.Success, "Unstarring unlocked entries should succeed");
                AssertEqual(0, svc2.StarredCount);

                // Locked history.dat must report ClearAsync failure (not silent success),
                // failed AddRecordAsync must clean up history.dat.tmp,
                // and ApplyRetentionAsync(0) while locked clears in-memory display immediately
                // while startup Load(0, true) cleans up the stale file once unlocked!
                using (var exclusiveLock = new FileStream(svc2.HistoryFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var lockedClear = await svc2.ClearAsync(deleteDiskFile: true);
                    AssertTrue(!lockedClear.Success, "ClearAsync must report failure when history.dat is locked");
                    AssertEqual(2, svc2.Count, "In-memory entries must remain consistent when ClearAsync fails");

                    var lockedAdd = await svc2.AddRecordAsync(new HistoryEntry { TimestampUtc = fakeNow, InputText = "tmp-in", OutputText = "tmp-out" }, 30, true);
                    AssertTrue(!lockedAdd.Success, "AddRecordAsync must report failure when atomic rename is blocked");
                    AssertTrue(!File.Exists(svc2.TempHistoryFilePath), "Failed write must clean up leftover .tmp file");

                    var lockedDisable = await svc2.ApplyRetentionAsync(retentionDays: 0, persistHistory: true);
                    AssertTrue(!lockedDisable.Success, "Disabling retention=0 while file locked must report cleanup failure");
                    AssertEqual(0, svc2.Count, "Disabling retention=0 must stop showing/searching unstarred entries immediately");
                }

                // Startup Load(0, true) after lock release must clean up stale history.dat (when no starred entries exist)
                using var svcRestart = new HistoryService(tempDir, () => fakeNow);
                svcRestart.Load(retentionDays: 0, persistHistory: true);
                AssertTrue(!File.Exists(svcRestart.HistoryFilePath), "Startup Load(0) must delete leftover unstarred history.dat");
                AssertEqual(0, svcRestart.Load(retentionDays: 30, persistHistory: true).Count, "Re-enabling after 0-day cleanup must not resurrect old unstarred records");

                // Stale leftover .tmp file must also be removed by ClearAsync()
                await svcRestart.AddRecordAsync(new HistoryEntry { TimestampUtc = fakeNow, InputText = "a", OutputText = "b" }, 30, persistHistory: true);
                File.WriteAllText(svcRestart.TempHistoryFilePath, "stale-tmp");
                var cleanClear = await svcRestart.ClearAsync(deleteDiskFile: true);
                AssertTrue(cleanClear.Success, "ClearAsync should succeed");
                AssertEqual(0, svcRestart.Count);
                AssertTrue(!File.Exists(svcRestart.HistoryFilePath), "history.dat must be deleted");
                AssertTrue(!File.Exists(svcRestart.TempHistoryFilePath), "history.dat.tmp must also be deleted");

                // Serial ordering: concurrent AddRecordAsync + ClearAsync must end cleanly with no resurrected file
                var addT = svcRestart.AddRecordAsync(new HistoryEntry { TimestampUtc = fakeNow, InputText = "race-in", OutputText = "race-out" }, 30, persistHistory: true);
                var clearT = svcRestart.ClearAsync(deleteDiskFile: true);
                await Task.WhenAll(addT, clearT);
                AssertEqual(0, svcRestart.Count);
                AssertTrue(!File.Exists(svcRestart.HistoryFilePath), "ClearAsync after AddRecordAsync must not be overwritten by stale snapshot");

                // Session-only switch deletes disk file
                await svcRestart.AddRecordAsync(new HistoryEntry { TimestampUtc = fakeNow, InputText = "session-in", OutputText = "session-out" }, 30, persistHistory: true);
                AssertTrue(File.Exists(svcRestart.HistoryFilePath), "history.dat should exist before session-only switch");
                var sessRes = await svcRestart.ApplyRetentionAsync(retentionDays: 30, persistHistory: false);
                AssertTrue(sessRes.Success, "Switching to session-only should succeed");
                AssertEqual(1, svcRestart.Count);
                AssertTrue(!File.Exists(svcRestart.HistoryFilePath), "Switching to session-only must delete history.dat");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        });

        // 14. Multimodal Image Messages, Vision OCR & Unsupported Model Detection
        await RunTest("Multimodal Image Messages, Vision OCR & Unsupported Model Detection", async () =>
        {
            var fakeImg = new ImageInput([0x89, 0x50, 0x4E, 0x47], "image/png", "shot.png", 100, 50);
            var ocrAction = TextAction.CreateImageOcrAction(isEnglish: false);
            var msgs = OpenAiCompatibleClient.BuildMultimodalMessages(ocrAction, string.Empty, fakeImg);
            AssertEqual(2, msgs.Count, "Standard OCR should produce system + user messages");
            var serialized = JsonSerializer.Serialize(msgs);
            AssertTrue(serialized.Contains("\"type\":\"image_url\"", StringComparison.Ordinal), "Must emit OpenAI image_url part");
            AssertTrue(serialized.Contains("data:image/png;base64,", StringComparison.Ordinal), "Must emit PNG data URL");

            var templatedAction = new TextAction { Name = "Custom", Prompt = "Extract {{text}} from image" };
            var templatedMsgs = OpenAiCompatibleClient.BuildMultimodalMessages(templatedAction, "invoice total", fakeImg);
            AssertEqual(1, templatedMsgs.Count);
            var templatedJson = JsonSerializer.Serialize(templatedMsgs);
            AssertTrue(templatedJson.Contains("Extract invoice total from image", StringComparison.Ordinal), "Templated text should be merged");
            AssertTrue(templatedJson.Contains("\"image_url\"", StringComparison.Ordinal), "Templated message should contain image_url");

            // Positive vision-unsupported patterns across major providers
            AssertTrue(OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.BadRequest, "Invalid content type. image_url is only supported by certain models."), "OpenAI image_url");
            AssertTrue(OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.BadRequest, "Invalid type for 'messages[1].content': expected a string, but got an array instead."), "OpenAI expected string");
            AssertTrue(OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.UnprocessableEntity, "Failed to deserialize: data did not match any variant of untagged enum ChatCompletionRequestContent"), "DeepSeek serde");
            AssertTrue(OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.BadRequest, "litellm.BadRequestError: deepseek-chat does not support vision"), "LiteLLM vision");
            AssertTrue(OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.BadRequest, "missing mmproj file for model"), "Ollama mmproj");
            AssertTrue(OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.BadRequest, "该模型不支持图片输入"), "Chinese vision error");
            AssertTrue(OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.UnsupportedMediaType, string.Empty), "HTTP 415");
            AssertTrue(OpenAiCompatibleClient.IsVisionUnsupportedError(null, "No endpoints found that support image input"), "SSE OpenRouter error");

            // Negative checks: auth, rate-limit, payload-too-large, vision-model transient image_url errors, and unrelated 400 errors must NOT be misclassified
            AssertTrue(!OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.Unauthorized, "image_url auth error"), "401 must not match");
            AssertTrue(!OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.TooManyRequests, "rate limit exceeded"), "429 must not match");
            AssertTrue(!OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.RequestEntityTooLarge, "payload too large"), "413 must not match");
            AssertTrue(!OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.BadRequest, "This model's maximum context length is 8192 tokens."), "Context length 400 must not match");
            AssertTrue(!OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.BadRequest, "Invalid image_url: failed to download image after timeout"), "Vision model download error must not match");
            AssertTrue(!OpenAiCompatibleClient.IsVisionUnsupportedError(HttpStatusCode.BadRequest, "image_url dimensions exceed maximum allowed size"), "Vision model dimension error must not match");

            // Mock server end-to-end tests: HTTP 400 vision error, SSE error frame, content_filter empty 200, plain empty 200, and HTTP 413
            var port = GetFreePort();
            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();
            var mode = "http400";
            using var cts = new CancellationTokenSource();

            var srvTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await server.GetContextAsync(); }
                    catch { break; }

                    if (mode == "http400")
                    {
                        ctx.Response.StatusCode = 400;
                        ctx.Response.ContentType = "application/json";
                        var b = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"unknown variant `image_url`, expected `text`\"}}");
                        await ctx.Response.OutputStream.WriteAsync(b);
                    }
                    else if (mode == "sse_err")
                    {
                        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                        var b = Encoding.UTF8.GetBytes("data: {\"error\":{\"message\":\"Model does not support multimodal input\"}}\n\n");
                        await ctx.Response.OutputStream.WriteAsync(b);
                    }
                    else if (mode == "content_filter")
                    {
                        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                        var b = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"content_filter\"}]}\n\ndata: [DONE]\n\n");
                        await ctx.Response.OutputStream.WriteAsync(b);
                    }
                    else if (mode == "empty200")
                    {
                        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                        var b = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{}}]}\n\ndata: [DONE]\n\n");
                        await ctx.Response.OutputStream.WriteAsync(b);
                    }
                    else if (mode == "http413")
                    {
                        ctx.Response.StatusCode = 413;
                        ctx.Response.ContentType = "application/json";
                        var b = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"Request Entity Too Large\"}}");
                        await ctx.Response.OutputStream.WriteAsync(b);
                    }

                    ctx.Response.Close();
                }
            });

            try
            {
                using var client = new OpenAiCompatibleClient();
                var s = new AppSettings
                {
                    BaseUrl = $"http://127.0.0.1:{port}/v1",
                    ApiKey = "k",
                    Model = "deepseek-chat",
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "zh-CN"
                };

                // 1) HTTP 400 vision unsupported
                mode = "http400";
                OpenAiClientException? ex1 = null;
                try { await client.StreamActionAsync(s, ocrAction, string.Empty, fakeImg, _ => { }, CancellationToken.None); }
                catch (OpenAiClientException ex) { ex1 = ex; }
                AssertTrue(ex1 is { IsVisionUnsupported: true }, "HTTP 400 image_url error must set IsVisionUnsupported=true");
                AssertTrue(ex1!.Message.Contains("deepseek-chat", StringComparison.Ordinal), "Error should name current model");

                // 2) SSE mid-stream vision unsupported
                mode = "sse_err";
                OpenAiClientException? ex2 = null;
                try { await client.StreamActionAsync(s, ocrAction, string.Empty, fakeImg, _ => { }, CancellationToken.None); }
                catch (OpenAiClientException ex) { ex2 = ex; }
                AssertTrue(ex2 is { IsVisionUnsupported: true }, "SSE multimodal error must set IsVisionUnsupported=true");

                // 3) HTTP 200 content_filter empty response -> NOT misclassified as vision-unsupported
                mode = "content_filter";
                OpenAiClientException? exFilter = null;
                try { await client.StreamActionAsync(s, ocrAction, string.Empty, fakeImg, _ => { }, CancellationToken.None); }
                catch (OpenAiClientException ex) { exFilter = ex; }
                AssertTrue(exFilter is { IsVisionUnsupported: false }, "content_filter empty response must NOT set IsVisionUnsupported=true");
                AssertTrue(exFilter!.Message.Contains("content_filter", StringComparison.Ordinal), "Error should mention content_filter");

                // 4) HTTP 200 plain empty response -> NOT falsely flagged as vision-unsupported
                mode = "empty200";
                OpenAiClientException? ex3 = null;
                try { await client.StreamActionAsync(s, ocrAction, string.Empty, fakeImg, _ => { }, CancellationToken.None); }
                catch (OpenAiClientException ex) { ex3 = ex; }
                AssertTrue(ex3 is { IsVisionUnsupported: false }, "Plain empty HTTP 200 must NOT misclassify as vision-unsupported");

                // 5) HTTP 413 payload too large -> not misclassified as vision unsupported
                mode = "http413";
                OpenAiClientException? ex4 = null;
                try { await client.StreamActionAsync(s, ocrAction, string.Empty, fakeImg, _ => { }, CancellationToken.None); }
                catch (OpenAiClientException ex) { ex4 = ex; }
                AssertTrue(ex4 is { IsVisionUnsupported: false }, "HTTP 413 must NOT be misclassified as vision-unsupported");
                AssertTrue(ex4!.Message.Contains("413", StringComparison.Ordinal), "HTTP 413 error should mention 413");
            }
            finally
            {
                cts.Cancel();
                server.Stop();
                await srvTask;
            }
        });

        // 15. In-place self-update: ZIP extraction safety, write-probe, arg parsing, full swap & rollback
        //     (process launch is stubbed so tests never start or kill the real running application)
        await RunTest("In-Place Self-Update Stage, Apply, Rollback & Arg Parsing", async () =>
        {
            // Arg parsing: only --wait-pid <pid> is accepted; NO directory is taken from the command line
            AssertTrue(InPlaceUpdateService.TryParseWaitPidArg(["--wait-pid", "4242"], out var pid),
                "wait-pid args must parse");
            AssertEqual(4242, pid);
            AssertTrue(InPlaceUpdateService.TryParseWaitPidArg(["--wait-pid", "4242", @"C:\anything"], out _),
                "Extra args after pid must be tolerated (and ignored)");
            AssertTrue(!InPlaceUpdateService.TryParseWaitPidArg(["--minimized"], out _), "Unrelated args must not match");
            AssertTrue(!InPlaceUpdateService.TryParseWaitPidArg(["--wait-pid", "abc"], out _), "Non-numeric pid must not parse");
            AssertTrue(!InPlaceUpdateService.TryParseWaitPidArg(["--wait-pid", "0"], out _), "pid 0 must not parse");
            AssertTrue(!InPlaceUpdateService.TryParseWaitPidArg(["--wait-pid"], out _), "Missing pid value must not parse");
            AssertTrue(!InPlaceUpdateService.TryParseWaitPidArg(null, out _), "Null args must not parse");

            var dir = Path.Combine(Path.GetTempPath(), "TrayTextInPlaceUpdate_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            try
            {
                // Staging dir is derived from the EXE location (same volume => atomic rename), never from args
                var appDirProbe = Path.Combine(dir, "appA");
                Directory.CreateDirectory(appDirProbe);
                AssertEqual(
                    Path.Combine(appDirProbe, InPlaceUpdateService.StagingDirectoryName),
                    InPlaceUpdateService.GetStagingDirectory(Path.Combine(appDirProbe, "TrayText.exe")));
                AssertTrue(InPlaceUpdateService.GetStagingDirectory(Path.Combine(appDirProbe, "TrayText.exe"))
                    .StartsWith(appDirProbe, StringComparison.OrdinalIgnoreCase),
                    "Staging dir must live next to the EXE (same volume)");

                // Security: CleanupStagingDirectory must ONLY delete the agreed staging folder name.
                // A directory with any other name must be left untouched, even when passed in explicitly.
                var victim = Path.Combine(dir, "Documents");
                Directory.CreateDirectory(victim);
                File.WriteAllText(Path.Combine(victim, "important.txt"), "keep me");
                InPlaceUpdateService.CleanupStagingDirectory(victim);
                InPlaceUpdateService.CleanupStagingDirectory(dir);
                InPlaceUpdateService.CleanupStagingDirectory(appDirProbe);
                AssertTrue(File.Exists(Path.Combine(victim, "important.txt")), "Non-staging directories must never be deleted");
                AssertTrue(Directory.Exists(dir) && Directory.Exists(appDirProbe), "Parent/app directories must survive cleanup");

                // A real staging dir IS cleaned up
                var realStaging = InPlaceUpdateService.GetStagingDirectory(Path.Combine(appDirProbe, "TrayText.exe"));
                Directory.CreateDirectory(Path.Combine(realStaging, "nested"));
                File.WriteAllText(Path.Combine(realStaging, "nested", "junk.bin"), "x");
                InPlaceUpdateService.CleanupStagingDirectory(realStaging);
                AssertTrue(!Directory.Exists(realStaging), "The agreed staging directory must be removed");
                // Write probe
                AssertTrue(InPlaceUpdateService.IsDirectoryWritable(dir), "Temp dir must be writable");
                AssertTrue(!InPlaceUpdateService.IsDirectoryWritable(Path.Combine(dir, "missing")), "Missing dir must not be writable");
                AssertEqual(0, Directory.GetFiles(dir, ".traytext-write-probe-*").Length, "Write probe must leave no file behind");

                // ZIP extraction: only root TrayText.exe is accepted
                var newExe = new byte[70 * 1024];
                newExe[0] = 0x4D; newExe[1] = 0x5A;
                var zipPath = Path.Combine(dir, "pkg.zip");
                using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    var entry = zip.CreateEntry("TrayText.exe");
                    using (var es = entry.Open()) { es.Write(newExe); }
                    var nested = zip.CreateEntry("sub/TrayText.exe");
                    using (var ns = nested.Open()) { ns.Write([1, 2, 3]); }
                }

                var extracted = Path.Combine(dir, "staged.exe");
                AssertTrue(InPlaceUpdateService.TryExtractMainExe(zipPath, extracted, true, out var extractErr),
                    "Root TrayText.exe must be extracted: " + extractErr);
                AssertEqual(newExe.Length, new FileInfo(extracted).Length, "Root entry must win over nested entries");

                var noMainZip = Path.Combine(dir, "nomain.zip");
                using (var zip = ZipFile.Open(noMainZip, ZipArchiveMode.Create))
                {
                    zip.CreateEntry("readme.txt");
                }
                AssertTrue(!InPlaceUpdateService.TryExtractMainExe(noMainZip, Path.Combine(dir, "x.exe"), true, out _),
                    "ZIP without root TrayText.exe must be rejected");

                AssertTrue(InPlaceUpdateService.LooksLikeExecutable(extracted), "MZ header must be recognized");
                var textFile = Path.Combine(dir, "text.exe");
                File.WriteAllText(textFile, "hello");
                AssertTrue(!InPlaceUpdateService.LooksLikeExecutable(textFile), "Non-MZ / too-small file must be rejected");

                // Full swap with stubbed launcher: current -> .old, staged -> current, launcher receives --wait-pid
                var appDir = Path.Combine(dir, "app");
                Directory.CreateDirectory(appDir);
                var currentPath = Path.Combine(appDir, "TrayText.exe");
                var oldBytes = new byte[70 * 1024];
                oldBytes[0] = 0x4D; oldBytes[1] = 0x5A; oldBytes[2] = 0x11;
                File.WriteAllBytes(currentPath, oldBytes);

                var staged = Path.Combine(dir, "new.exe");
                File.Copy(extracted, staged);

                string? launchedArgs = null;
                var plan = new InPlaceUpdatePlan(true, null, currentPath, staged, dir, false);
                var (ok, msg) = InPlaceUpdateService.ApplyUpdate(plan, 4242, true, args => { launchedArgs = args; return true; });
                AssertTrue(ok, "ApplyUpdate must succeed: " + msg);
                AssertTrue(File.Exists(currentPath + InPlaceUpdateService.OldExeExtension), "Old EXE must be kept as .old backup");
                AssertTrue(!File.Exists(staged), "Staged file must be moved into place");
                AssertEqual(0x00, File.ReadAllBytes(currentPath)[2], "Current path must now hold the NEW binary");
                AssertEqual(0x11, File.ReadAllBytes(currentPath + InPlaceUpdateService.OldExeExtension)[2], "Backup must hold the OLD binary");
                AssertEqual("--wait-pid 4242", launchedArgs, "Launcher must receive exactly '--wait-pid <pid>' and no directory");

                // CleanupBackup removes the .old backup
                InPlaceUpdateService.CleanupBackup(currentPath);
                AssertTrue(!File.Exists(currentPath + InPlaceUpdateService.OldExeExtension), "CleanupBackup must delete .old");

                // Rollback: launcher fails -> previous version restored, no .old left behind.
                // Reset the "app" to a known OLD binary first, since the successful swap above already replaced it.
                File.Copy(extracted, staged, overwrite: true);
                File.WriteAllBytes(currentPath, oldBytes);
                var (ok2, msg2) = InPlaceUpdateService.ApplyUpdate(plan, 4242, true, _ => false);
                AssertTrue(!ok2, "ApplyUpdate must report failure when the new version cannot start: " + msg2);
                AssertEqual(0x11, File.ReadAllBytes(currentPath)[2], "Failed launch must restore the OLD binary");
                AssertTrue(!File.Exists(currentPath + InPlaceUpdateService.OldExeExtension), "Failed launch must leave no .old backup");
                AssertTrue(msg2!.Contains("restored", StringComparison.Ordinal), "Failure message must state the previous version was restored");

                // Rollback when the launcher THROWS: the underlying reason must surface in the message (not be swallowed)
                File.Copy(extracted, staged, overwrite: true);
                File.WriteAllBytes(currentPath, oldBytes);
                var (okThrow, msgThrow) = InPlaceUpdateService.ApplyUpdate(plan, 4242, true, _ => throw new InvalidOperationException("blocked by EDR"));
                AssertTrue(!okThrow, "Throwing launcher must be reported as failure");
                AssertTrue(msgThrow!.Contains("blocked by EDR", StringComparison.Ordinal), "Launch exception text must be surfaced, got: " + msgThrow);
                AssertEqual(0x11, File.ReadAllBytes(currentPath)[2], "Throwing launcher must still restore the OLD binary");
                AssertTrue(!File.Exists(currentPath + InPlaceUpdateService.OldExeExtension), "Throwing launcher must leave no .old backup");

                // Missing staged file -> fails without touching current program
                var badPlan = new InPlaceUpdatePlan(true, null, currentPath, Path.Combine(dir, "missing.exe"), dir, false);
                var (ok3, _) = InPlaceUpdateService.ApplyUpdate(badPlan, 4242, true, _ => true);
                AssertTrue(!ok3, "Missing staged file must fail");
                AssertEqual(0x11, File.ReadAllBytes(currentPath)[2], "Current program must be untouched on failure");
                AssertTrue(!File.Exists(currentPath + InPlaceUpdateService.OldExeExtension), "Missing staged file must not create a backup");

                // End-to-end StageAsync against mock server: download + SHA256 verify + ZIP extract
                var port = GetFreePort();
                using var server = new HttpListener();
                server.Prefixes.Add($"http://127.0.0.1:{port}/");
                server.Start();
                var zipBytes = File.ReadAllBytes(zipPath);
                var sums = Convert.ToHexString(SHA256.HashData(zipBytes)) + "  pkg.zip";
                using var cts = new CancellationTokenSource();
                var srvTask = Task.Run(async () =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await server.GetContextAsync(); }
                        catch { break; }
                        byte[] b = ctx.Request.Url!.AbsolutePath.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal)
                            ? Encoding.UTF8.GetBytes(sums)
                            : zipBytes;
                        ctx.Response.ContentLength64 = b.Length;
                        await ctx.Response.OutputStream.WriteAsync(b);
                        ctx.Response.Close();
                    }
                });

                try
                {
                    var settings = new AppSettings { ProxyMode = ProxyMode.Direct, UiLanguage = "en-US" };
                    var asset = new UpdateReleaseAsset("pkg.zip", $"http://127.0.0.1:{port}/files/pkg.zip", zipBytes.Length);
                    var release = new UpdateCheckResult(true, true, "1.0.6", "1.0.7", "", "",
                        [asset, new UpdateReleaseAsset("SHA256SUMS.txt", $"http://127.0.0.1:{port}/files/SHA256SUMS.txt", 0)],
                        "update available");
                    var staging = Path.Combine(dir, "staging");
                    var stageResult = await InPlaceUpdateService.StageAsync(settings, new UpdateService(), release, asset,
                        currentPath, staging, null, CancellationToken.None);
                    AssertTrue(stageResult.Success && stageResult.StagedExePath is not null,
                        "StageAsync must download, verify and extract: " + stageResult.Message);
                    AssertTrue(stageResult.IsStandaloneZip, "ZIP asset must be flagged as standalone");
                    AssertTrue(InPlaceUpdateService.LooksLikeExecutable(stageResult.StagedExePath!), "Staged EXE must be valid");
                    AssertEqual(0x11, File.ReadAllBytes(currentPath)[2], "StageAsync must never modify the running program");

                    // Tampered checksum must abort staging
                    var tampered = release with
                    {
                        Assets = [asset, new UpdateReleaseAsset("SHA256SUMS.txt", $"http://127.0.0.1:{port}/files/wrong.txt", 0)]
                    };
                    var badStage = await InPlaceUpdateService.StageAsync(settings, new UpdateService(), tampered, asset,
                        currentPath, staging, null, CancellationToken.None);
                    AssertTrue(!badStage.Success, "Checksum mismatch must abort staging");
                }
                finally
                {
                    cts.Cancel();
                    server.Stop();
                    await srvTask.WaitAsync(TimeSpan.FromSeconds(3));
                }
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        });

        // 16. Code Review Regressions: profile sync, elevated updater guards & thinking heuristic
        await RunTest("Profile Sync, Elevated Updater Guards & Thinking Error Heuristic", () =>
        {
            // A. EnsureProfilesInitialized fallback must sync top-level fields with Profiles[0]
            var desynced = new AppSettings
            {
                ActiveProfileId = "missing-id",
                BaseUrl = "https://stale.example/v1",
                Model = "stale-model",
                Profiles =
                [
                    new ApiProfile
                    {
                        Id = "real-1",
                        Name = "Primary",
                        BaseUrl = "https://api.openai.com/v1",
                        ApiKey = "sk-test",
                        Model = "gpt-5",
                        CachedModels = ["gpt-5", "gpt-4.1"]
                    }
                ]
            };
            var active = desynced.EnsureProfilesInitialized();
            AssertEqual("real-1", active.Id);
            AssertEqual("https://api.openai.com/v1", desynced.BaseUrl);
            AssertEqual("gpt-5", desynced.Model);
            AssertEqual(2, desynced.CachedModels.Count);

            // B. Fresh SettingsService.LoadSettings must initialize Profiles
            var emptyDir = Path.Combine(Path.GetTempPath(), "TrayTextEmptyCfg_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var fresh = new SettingsService(emptyDir).LoadSettings();
                AssertTrue(fresh.Profiles.Count == 1, "Fresh settings must initialize default profile");
                AssertEqual(fresh.Profiles[0].Id, fresh.ActiveProfileId);
            }
            finally
            {
                if (Directory.Exists(emptyDir)) Directory.Delete(emptyDir, true);
            }

            // C. Elevated apply arg parser rejects non-.exe targets
            AssertTrue(
                !InPlaceUpdateService.TryParseElevatedApplyArgs(
                    ["--elevated-apply", "1234", @"C:\traytext\not-an-exe.txt"],
                    out _, out _),
                "Non-.exe target path must be rejected");

            // D. ExecuteElevatedApply rejects self-overwrite and outside-staging-dir when enforced
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextElevGuard_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tempDir);
            try
            {
                var fakeExe = Path.Combine(tempDir, "TrayText.exe");
                File.WriteAllBytes(fakeExe, new byte[1024]);
                AssertTrue(
                    !InPlaceUpdateService.ExecuteElevatedApply(fakeExe, 999999, fakeExe, out var selfErr),
                    "Self-overwrite must be rejected");
                AssertTrue(!string.IsNullOrWhiteSpace(selfErr), "Error message must explain self-overwrite rejection");

                var evilExe = Path.Combine(tempDir, "Target.exe");
                AssertTrue(
                    !InPlaceUpdateService.ExecuteElevatedApply(fakeExe, 999999, evilExe, out var nameErr, enforceFallbackStagingDir: false),
                    "Arbitrary non-TrayText executable name must be rejected");
                AssertTrue(!string.IsNullOrWhiteSpace(nameErr), "Error message must explain target name rejection");

                var targetExe = Path.Combine(tempDir, "TrayText-v1.0.9-win-x64-lite.exe");
                AssertTrue(
                    !InPlaceUpdateService.ExecuteElevatedApply(fakeExe, 999999, targetExe, out var dirErr, enforceFallbackStagingDir: true),
                    "Outside staging dir must be rejected when enforceFallbackStagingDir is true");
                AssertTrue(!string.IsNullOrWhiteSpace(dirErr), "Error message must explain staging dir rejection");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }

            // E. Thinking error heuristic must NOT trigger on unrelated model-name errors
            AssertTrue(
                !OpenAiCompatibleClient.IsUnsupportedThinkingParamError(
                    System.Net.HttpStatusCode.BadRequest,
                    "{\"error\":{\"message\":\"invalid model: qwen-thinking-preview\"}}"),
                "Invalid model error mentioning 'thinking' in model name must not trigger thinking fallback retry");
            AssertTrue(
                OpenAiCompatibleClient.IsUnsupportedThinkingParamError(
                    System.Net.HttpStatusCode.BadRequest,
                    "{\"error\":{\"message\":\"Unrecognized request argument supplied: reasoning_effort\"}}"),
                "Explicit reasoning_effort error must trigger fallback retry");
            AssertTrue(
                OpenAiCompatibleClient.IsUnsupportedThinkingParamError(
                    System.Net.HttpStatusCode.BadRequest,
                    "{\"error\":{\"message\":\"unknown field: \\\"thinking\\\"\"}}"),
                "Explicit quoted thinking field error must trigger fallback retry");

            return Task.CompletedTask;
        });

        // 17. DisableThinking payload mapping & automatic fallback retry when upstream rejects parameter
        await RunTest("DisableThinking Payload Mapping & Fallback Retry", async () =>
        {
            var action = TextAction.CreateDefaults("en-US")[0];

            var offPayload = OpenAiCompatibleClient.BuildChatCompletionsPayload(
                new AppSettings { BaseUrl = "https://api.openai.com/v1", Model = "gpt-5", DisableThinking = false },
                action, "hello");
            AssertTrue(!offPayload.ContainsKey("reasoning_effort"), "Off mode must not add reasoning_effort");
            AssertTrue(!offPayload.ContainsKey("enable_thinking"), "Off mode must not add enable_thinking");
            AssertTrue(!offPayload.ContainsKey("thinking"), "Off mode must not add thinking");
            AssertTrue(!offPayload.ContainsKey("think"), "Off mode must not add think");

            var openaiPayload = OpenAiCompatibleClient.BuildChatCompletionsPayload(
                new AppSettings { BaseUrl = "https://api.openai.com/v1", Model = "gpt-5", DisableThinking = true },
                action, "hello");
            AssertEqual("none", openaiPayload["reasoning_effort"]?.ToString());

            var qwenPayload = OpenAiCompatibleClient.BuildChatCompletionsPayload(
                new AppSettings { BaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1", Model = "qwen3-32b", DisableThinking = true },
                action, "hello");
            AssertEqual(false, qwenPayload["enable_thinking"]);

            var deepseekPayload = OpenAiCompatibleClient.BuildChatCompletionsPayload(
                new AppSettings { BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-chat", DisableThinking = true },
                action, "hello");
            var thinkingObj = (Dictionary<string, object>)deepseekPayload["thinking"];
            AssertEqual("disabled", thinkingObj["type"]?.ToString());

            var ollamaPayload = OpenAiCompatibleClient.BuildChatCompletionsPayload(
                new AppSettings { BaseUrl = "http://127.0.0.1:11434/v1", Model = "llama3.3", DisableThinking = true },
                action, "hello");
            AssertEqual(false, ollamaPayload["think"]);

            // End-to-end fallback: first request has reasoning_effort and gets 400; client retries once without it
            var port = GetFreePort();
            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            var seenBodies = new List<string>();
            using var serverCts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await server.GetContextAsync(); }
                    catch { break; }

                    using var bodyReader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var body = await bodyReader.ReadToEndAsync();
                    seenBodies.Add(body);

                    if (body.Contains("reasoning_effort", StringComparison.Ordinal))
                    {
                        ctx.Response.StatusCode = 400;
                        ctx.Response.ContentType = "application/json";
                        var err = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"Unrecognized request argument supplied: reasoning_effort\"}}");
                        await ctx.Response.OutputStream.WriteAsync(err);
                        ctx.Response.Close();
                    }
                    else
                    {
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                        var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Fast fallback OK\"}}]}\n\ndata: [DONE]\n\n";
                        var bytes = Encoding.UTF8.GetBytes(sse);
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                }
            });

            try
            {
                using var client = new OpenAiCompatibleClient();
                var answer = new StringBuilder();
                var s = new AppSettings
                {
                    BaseUrl = $"http://127.0.0.1:{port}/v1",
                    Model = "gpt-4o-mini",
                    DisableThinking = true,
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US"
                };

                await client.StreamActionAsync(s, action, "test input", chunk =>
                {
                    if (!string.IsNullOrEmpty(chunk.AnswerDelta)) answer.Append(chunk.AnswerDelta);
                }, CancellationToken.None);

                AssertEqual(2, seenBodies.Count, "Client must retry once without disable-thinking param after 400");
                AssertTrue(seenBodies[0].Contains("reasoning_effort"), "First attempt must send reasoning_effort");
                AssertTrue(!seenBodies[1].Contains("reasoning_effort"), "Retry attempt must omit reasoning_effort");
                AssertEqual("Fast fallback OK", answer.ToString());
            }
            finally
            {
                serverCts.Cancel();
                server.Stop();
                try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
        });

        // 18. TextDiffEngine (EN + CJK) & DiffFlowRenderer
        await RunTest("TextDiffEngine Word/CJK Diff & DiffFlowRenderer", () =>
        {
            var enDiff = TextDiffEngine.ComputeDiff("This is a bad sentence.", "This is a great sentence.");
            AssertTrue(enDiff.Any(s => s.Op == DiffOp.Delete && s.Text.Contains("bad")), "EN diff must mark deleted word");
            AssertTrue(enDiff.Any(s => s.Op == DiffOp.Insert && s.Text.Contains("great")), "EN diff must mark inserted word");
            AssertTrue(enDiff.Any(s => s.Op == DiffOp.Equal && s.Text.Contains("This is a")), "EN diff must keep equal prefix");

            var zhDiff = TextDiffEngine.ComputeDiff("今天天气很不好。", "今天天气非常好。");
            AssertTrue(zhDiff.Any(s => s.Op == DiffOp.Delete && s.Text.Contains("很不")), "CJK diff must mark deleted chars");
            AssertTrue(zhDiff.Any(s => s.Op == DiffOp.Insert && s.Text.Contains("非常")), "CJK diff must mark inserted chars");

            var sameDiff = TextDiffEngine.ComputeDiff("identical", "identical");
            AssertEqual(1, sameDiff.Count);
            AssertEqual(DiffOp.Equal, sameDiff[0].Op);
            return Task.CompletedTask;
        });

        // 19. Elevated In-Place Update Arg Parsing, ApiProfile.ToString & ColorTheme
        await RunTest("Elevated Update Args, ApiProfile.ToString & ColorTheme", () =>
        {
            AssertTrue(
                InPlaceUpdateService.TryParseElevatedApplyArgs(
                    ["--elevated-apply", "1234", @"C:\traytext\TrayText.exe"],
                    out var pid, out var target),
                "Valid elevated apply args must parse");
            AssertEqual(1234, pid);
            AssertEqual(@"C:\traytext\TrayText.exe", target);

            AssertTrue(
                !InPlaceUpdateService.TryParseElevatedApplyArgs(
                    ["--elevated-apply", "1234", "relative.exe"],
                    out _, out _),
                "Relative target path must be rejected");

            AssertTrue(
                InPlaceUpdateService.TryParseHandoffApplyArgs(
                    ["--handoff-apply", "4321", @"C:\traytext\TrayText.exe"],
                    out var handoffPid, out var handoffTarget),
                "Valid handoff apply args must parse");
            AssertEqual(4321, handoffPid);
            AssertEqual(@"C:\traytext\TrayText.exe", handoffTarget);

            AssertTrue(
                !InPlaceUpdateService.TryParseHandoffApplyArgs(
                    ["--handoff-apply", "4321", @"C:\Windows\System32\cmd.exe"],
                    out _, out _),
                "Non-TrayText handoff target must be rejected");

            var p = new ApiProfile { Name = "DeepSeek Prod" };
            AssertEqual("DeepSeek Prod", p.ToString());

            var s = new AppSettings { ColorTheme = AppColorTheme.Emerald };
            AssertEqual(AppColorTheme.Emerald, s.Clone().ColorTheme);
            return Task.CompletedTask;
        });

        // 20. Dedicated OCR API Settings, Mistral /v1/ocr & OpenRouter Vision Routing
        await RunTest("Dedicated OCR Settings, Mistral /v1/ocr & OpenRouter Vision", async () =>
        {
            // A. Endpoint routing & URL normalization
            AssertEqual(
                "https://api.mistral.ai/v1/ocr",
                OpenAiCompatibleClient.ResolveOcrRequestUrl(OcrProvider.Mistral, AppSettings.MistralBaseUrl, "mistral-ocr-latest", isEnglish: true));
            AssertEqual(
                "https://api.mistral.ai/v1/chat/completions",
                OpenAiCompatibleClient.ResolveOcrRequestUrl(OcrProvider.Mistral, AppSettings.MistralBaseUrl, "pixtral-large-latest", isEnglish: true));
            AssertEqual(
                "https://openrouter.ai/api/v1/chat/completions",
                OpenAiCompatibleClient.ResolveOcrRequestUrl(OcrProvider.OpenRouter, AppSettings.OpenRouterBaseUrl, "google/gemini-2.5-flash", isEnglish: true));

            // B. Persistence & DPAPI encryption of OcrApiKey
            var tempCfg = Path.Combine(Path.GetTempPath(), "TrayTextOcrCfg_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var svc = new SettingsService(tempCfg);
                var toSave = new AppSettings
                {
                    BaseUrl = "https://api.openai.com/v1",
                    Model = "gpt-5",
                    OcrProvider = OcrProvider.Mistral,
                    OcrBaseUrl = AppSettings.MistralBaseUrl,
                    OcrApiKey = "mistral-secret-ocr-key",
                    OcrModel = "mistral-ocr-latest",
                    OcrCachedModels = ["mistral-ocr-latest", "pixtral-large-latest"]
                };
                svc.SaveSettings(toSave);
                var rawJson = File.ReadAllText(svc.SettingsFilePath);
                AssertTrue(!rawJson.Contains("mistral-secret-ocr-key", StringComparison.Ordinal),
                    "OcrApiKey must not be saved in plaintext");

                var loaded = svc.LoadSettings();
                AssertEqual(OcrProvider.Mistral, loaded.OcrProvider);
                AssertEqual("mistral-secret-ocr-key", loaded.OcrApiKey);
                AssertEqual("mistral-ocr-latest", loaded.OcrModel);
                AssertEqual(2, loaded.OcrCachedModels.Count);
            }
            finally
            {
                if (Directory.Exists(tempCfg)) Directory.Delete(tempCfg, true);
            }

            // C. End-to-end mock Mistral /v1/ocr + OpenRouter /models vision sorting
            var port = GetFreePort();
            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            string? seenOcrPath = null;
            string? seenOcrBody = null;
            string? seenOcrAuth = null;

            using var cts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await server.GetContextAsync(); }
                    catch { break; }

                    var path = ctx.Request.Url!.AbsolutePath;
                    if (path.EndsWith("/ocr", StringComparison.OrdinalIgnoreCase))
                    {
                        seenOcrPath = path;
                        seenOcrAuth = ctx.Request.Headers["Authorization"];
                        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        seenOcrBody = await reader.ReadToEndAsync();

                        var respJson = """
                        {
                          "model": "mistral-ocr-latest",
                          "pages": [
                            { "index": 0, "markdown": "Invoice #1024\nTotal: $42.00" },
                            { "index": 1, "markdown": "Thank you!" }
                          ]
                        }
                        """;
                        var bytes = Encoding.UTF8.GetBytes(respJson);
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                    else if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
                    {
                        var modelsJson = """
                        {
                          "data": [
                            { "id": "aaa/text-only-model", "architecture": { "input_modalities": ["text"] } },
                            { "id": "zzz/vision-model", "architecture": { "input_modalities": ["text", "image"] } }
                          ]
                        }
                        """;
                        var bytes = Encoding.UTF8.GetBytes(modelsJson);
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                    }
                }
            });

            try
            {
                using var client = new OpenAiCompatibleClient();
                var sampleImage = new ImageInput([0x89, 0x50, 0x4E, 0x47], "image/png", "receipt.png", 100, 100);
                var mistralSettings = new AppSettings
                {
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US",
                    OcrProvider = OcrProvider.Mistral,
                    OcrBaseUrl = $"http://127.0.0.1:{port}/v1",
                    OcrApiKey = "sk-mistral-demo",
                    OcrModel = "mistral-ocr-latest"
                };

                var output = new StringBuilder();
                await client.StreamImageOcrAsync(
                    mistralSettings,
                    sampleImage,
                    optionalUserPrompt: null,
                    chunk => output.Append(chunk.AnswerDelta),
                    CancellationToken.None);

                AssertEqual("/v1/ocr", seenOcrPath);
                AssertEqual("Bearer sk-mistral-demo", seenOcrAuth);
                AssertTrue(seenOcrBody is not null && seenOcrBody.Contains("\"type\":\"image_url\"", StringComparison.Ordinal),
                    "Mistral OCR payload must include document.type=image_url");
                AssertTrue(seenOcrBody is not null && seenOcrBody.Contains("data:image/png;base64,", StringComparison.Ordinal),
                    "Mistral OCR payload must include base64 image data URL");
                AssertEqual("Invoice #1024\nTotal: $42.00\n\nThank you!", output.ToString());

                // OpenRouter /models prioritizes image-capable models ahead of text-only models
                var openRouterSettings = new AppSettings
                {
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US",
                    OcrProvider = OcrProvider.OpenRouter,
                    OcrBaseUrl = $"http://127.0.0.1:{port}/v1",
                    OcrApiKey = "sk-or-demo",
                    OcrModel = "google/gemini-2.5-flash"
                };
                var modelTest = await client.TestOcrConnectionAndListModelsAsync(openRouterSettings, CancellationToken.None);
                AssertTrue(modelTest.Success, "OpenRouter /models test should succeed");
                AssertEqual("zzz/vision-model", modelTest.Models[0], "Vision model must be prioritized before text-only model");
            }
            finally
            {
                cts.Cancel();
                server.Stop();
                try { await serverTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            }
        });

        // 21. Meeting Audio Dual-Channel Joiner, STT DPAPI Settings & Multi-Provider STT Client (Deepgram/Mistral/xAI/OpenRouter)
        await RunTest("Meeting Audio Joiner, STT DPAPI Settings & Multi-Provider STT Client", async () =>
        {
            // A. AudioStreamJoiner silence-aligned dual-channel pairing & stereo 16-bit interleaving
            var joiner = new AudioStreamJoiner(maxLag: 4);
            var spkChunk = new float[1600];
            Array.Fill(spkChunk, 0.5f);
            var micChunk = new float[1600];
            Array.Fill(micChunk, -0.25f);

            var emitted = new List<(float[] Mic, float[] Spk)>();
            for (var i = 0; i < 6; i++)
            {
                joiner.PushSpeaker(spkChunk);
                while (joiner.TryPopPair(micReady: true, speakerReady: true, out var m, out var s))
                {
                    emitted.Add((m, s));
                }
            }
            AssertTrue(emitted.Count >= 2, "Pushing >maxLag speaker chunks must emit silence-padded mic pairs");
            AssertTrue(emitted[0].Mic.All(v => v == 0f), "Auto-padded mic frame must be silence");
            AssertTrue(Math.Abs(emitted[0].Spk[0] - 0.5f) < 0.001f, "Speaker frame must be preserved");

            joiner.PushMic(micChunk);
            AssertTrue(joiner.TryPopPair(micReady: true, speakerReady: true, out var pairedMic, out var pairedSpk),
                "Matching mic chunk must pair immediately with queued speaker chunk");
            var stereo = AudioStreamJoiner.InterleaveStereo16(pairedMic, pairedSpk);
            AssertEqual(1600 * 4, stereo.Length, "1600 stereo 16-bit frames must be 6400 bytes");
            var leftSample = BitConverter.ToInt16(stereo, 0);
            var rightSample = BitConverter.ToInt16(stereo, 2);
            AssertTrue(leftSample < -7000 && leftSample > -9000, $"Left channel (mic -0.25) out of range: {leftSample}");
            AssertTrue(rightSample > 15000 && rightSample < 17500, $"Right channel (spk +0.5) out of range: {rightSample}");
            AssertTrue(AudioStreamJoiner.ComputePeakLevel(spkChunk) > 0.49f, "ComputePeakLevel should report ~0.5");

            var drained = joiner.DrainRemaining();
            AssertTrue(drained.Count > 0, "DrainRemaining should flush queued trailing frames");

            // B. STT URL Resolution across all providers
            AssertEqual("https://api.deepgram.com/v1/listen",
                AudioTranscriptionClient.ResolveTranscriptionUrl(SttProvider.Deepgram, AppSettings.DeepgramBaseUrl, isEnglish: true));
            AssertEqual("https://api.deepgram.com/v1/projects",
                AudioTranscriptionClient.ResolveModelsUrl(SttProvider.Deepgram, AppSettings.DeepgramBaseUrl, isEnglish: true));
            AssertEqual("https://api.mistral.ai/v1/audio/transcriptions",
                AudioTranscriptionClient.ResolveTranscriptionUrl(SttProvider.Mistral, AppSettings.MistralBaseUrl, isEnglish: true));
            AssertEqual("https://api.x.ai/v1/stt",
                AudioTranscriptionClient.ResolveTranscriptionUrl(SttProvider.Xai, AppSettings.XaiBaseUrl, isEnglish: true));
            AssertEqual("https://openrouter.ai/api/v1/audio/transcriptions",
                AudioTranscriptionClient.ResolveTranscriptionUrl(SttProvider.OpenRouter, AppSettings.OpenRouterBaseUrl, isEnglish: true));
            AssertEqual("https://openrouter.ai/api/v1/audio/transcriptions/models",
                AudioTranscriptionClient.ResolveModelsUrl(SttProvider.OpenRouter, AppSettings.OpenRouterBaseUrl, isEnglish: true));

            // C. STT DPAPI Settings persistence & Clone
            var tempCfg = Path.Combine(Path.GetTempPath(), "TrayTextSttCfg_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var svc = new SettingsService(tempCfg);
                var toSave = new AppSettings
                {
                    BaseUrl = "https://api.openai.com/v1",
                    Model = "gpt-5",
                    SttProvider = SttProvider.Xai,
                    SttBaseUrl = AppSettings.XaiBaseUrl,
                    SttApiKey = "xai-top-secret-stt-key",
                    SttModel = "grok-voice-transcribe-2.0",
                    SttDiarize = true,
                    SttCachedModels = ["grok-voice-transcribe-2.0", "grok-stt"]
                };
                svc.SaveSettings(toSave);
                var rawJson = File.ReadAllText(svc.SettingsFilePath);
                AssertTrue(!rawJson.Contains("xai-top-secret-stt-key", StringComparison.Ordinal),
                    "SttApiKey must not be saved in plaintext");

                var loaded = svc.LoadSettings();
                AssertEqual(SttProvider.Xai, loaded.SttProvider);
                AssertEqual("xai-top-secret-stt-key", loaded.SttApiKey);
                AssertEqual("grok-voice-transcribe-2.0", loaded.SttModel);
                AssertTrue(loaded.SttDiarize, "SttDiarize should persist");
                AssertEqual(2, loaded.SttCachedModels.Count);

                var cloned = loaded.Clone();
                AssertEqual("xai-top-secret-stt-key", cloned.SttApiKey);
                AssertEqual(SttProvider.Xai, cloned.SttProvider);
            }
            finally
            {
                if (Directory.Exists(tempCfg)) Directory.Delete(tempCfg, true);
            }

            // D. End-to-end mock server verification for Deepgram, Mistral, xAI, and OpenRouter
            var port = GetFreePort();
            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            string? dgAuth = null;
            string? dgQuery = null;
            int dgBodyLen = 0;
            string? mistralAuth = null;
            string? mistralBody = null;
            string? xaiAuth = null;
            string? xaiBody = null;
            string? orAuth = null;
            string? orReferer = null;
            string? orBody = null;

            using var cts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await server.GetContextAsync(); }
                    catch { break; }

                    var path = ctx.Request.Url!.AbsolutePath;
                    if (path.EndsWith("/listen", StringComparison.OrdinalIgnoreCase))
                    {
                        dgAuth = ctx.Request.Headers["Authorization"];
                        dgQuery = ctx.Request.Url.Query;
                        using var ms = new MemoryStream();
                        await ctx.Request.InputStream.CopyToAsync(ms);
                        dgBodyLen = (int)ms.Length;

                        var resp = """
                        {
                          "results": {
                            "utterances": [
                              { "start": 1.0, "end": 3.5, "channel": 0, "speaker": 0, "transcript": "Hello team, let us review Q3." },
                              { "start": 4.0, "end": 7.2, "channel": 1, "speaker": 0, "transcript": "Sounds good, revenue grew 20%." }
                            ]
                          }
                        }
                        """;
                        var bytes = Encoding.UTF8.GetBytes(resp);
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                    else if (path.EndsWith("/stt", StringComparison.OrdinalIgnoreCase))
                    {
                        xaiAuth = ctx.Request.Headers["Authorization"];
                        using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        xaiBody = await sr.ReadToEndAsync();

                        var resp = """{"text":"xAI Grok voice transcript ok"}""";
                        var bytes = Encoding.UTF8.GetBytes(resp);
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                    else if (path.EndsWith("/audio/transcriptions/models", StringComparison.OrdinalIgnoreCase))
                    {
                        var resp = """{"data":[{"id":"openai/gpt-transcribe"},{"id":"google/chirp-3"}]}""";
                        var bytes = Encoding.UTF8.GetBytes(resp);
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                    else if (path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase))
                    {
                        var ctHeader = ctx.Request.ContentType ?? string.Empty;
                        if (ctHeader.Contains("application/json", StringComparison.OrdinalIgnoreCase))
                        {
                            orAuth = ctx.Request.Headers["Authorization"];
                            orReferer = ctx.Request.Headers["HTTP-Referer"];
                            using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                            orBody = await sr.ReadToEndAsync();

                            var resp = """{"text":"OpenRouter audio transcript ok"}""";
                            var bytes = Encoding.UTF8.GetBytes(resp);
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.OutputStream.WriteAsync(bytes);
                            ctx.Response.Close();
                        }
                        else
                        {
                            mistralAuth = ctx.Request.Headers["Authorization"];
                            using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                            mistralBody = await sr.ReadToEndAsync();

                            var resp = """
                            {
                              "segments": [
                                { "start": 0.0, "end": 2.5, "speaker_id": "speaker_0", "text": "Mistral Voxtral segment one." }
                              ]
                            }
                            """;
                            var bytes = Encoding.UTF8.GetBytes(resp);
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.OutputStream.WriteAsync(bytes);
                            ctx.Response.Close();
                        }
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                    }
                }
            });

            try
            {
                var sttClient = new AudioTranscriptionClient();
                var fakeM4a = new AudioChunkSlice([0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "meeting.m4a", "m4a", "audio/mp4", 2, TimeSpan.FromMinutes(10));

                // 1. Deepgram multichannel + diarize + Token auth + offset-adjusted timestamps
                var dgSettings = new AppSettings
                {
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US",
                    SttProvider = SttProvider.Deepgram,
                    SttBaseUrl = $"http://127.0.0.1:{port}/v1",
                    SttApiKey = "dg-test-key",
                    SttModel = "nova-3",
                    SttDiarize = true
                };
                var dgText = await sttClient.TranscribeSlicesAsync(dgSettings, [fakeM4a], null, CancellationToken.None);
                AssertEqual("Token dg-test-key", dgAuth, "Deepgram must use Authorization: Token <key>");
                AssertTrue(dgQuery is not null && dgQuery.Contains("multichannel=true") && dgQuery.Contains("diarize=true"),
                    "Deepgram query must enable multichannel=true and diarize=true");
                AssertEqual(8, dgBodyLen, "Deepgram must receive raw binary audio bytes");
                AssertTrue(dgText.Contains("[10:01] Me: Hello team, let us review Q3."), "Deepgram ch0 must map to Me with 10m offset: " + dgText);
                AssertTrue(dgText.Contains("[10:04] Remote 1: Sounds good, revenue grew 20%."), "Deepgram ch1 must map to Remote 1: " + dgText);

                static int IndexOfFormField(string body, string field)
                {
                    var quoted = body.IndexOf($"name=\"{field}\"", StringComparison.OrdinalIgnoreCase);
                    return quoted >= 0 ? quoted : body.IndexOf($"name={field}", StringComparison.OrdinalIgnoreCase);
                }

                // 2. Mistral multipart + diarize
                var mistralSettings = new AppSettings
                {
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US",
                    SttProvider = SttProvider.Mistral,
                    SttBaseUrl = $"http://127.0.0.1:{port}/v1",
                    SttApiKey = "mistral-stt-key",
                    SttModel = "voxtral-mini-latest",
                    SttDiarize = true
                };
                var mistralText = await sttClient.TranscribeSlicesAsync(mistralSettings, [fakeM4a with { Offset = TimeSpan.Zero }], null, CancellationToken.None);
                AssertEqual("Bearer mistral-stt-key", mistralAuth);
                AssertTrue(mistralBody is not null && mistralBody.Contains("voxtral-mini-latest") && IndexOfFormField(mistralBody, "diarize") >= 0,
                    "Mistral multipart must include model and diarize");
                AssertTrue(mistralText.Contains("Mistral Voxtral segment one."), "Mistral transcript mismatch: " + mistralText);

                // 3. xAI multipart where file part MUST come strictly AFTER model & diarize fields
                var xaiSettings = new AppSettings
                {
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US",
                    SttProvider = SttProvider.Xai,
                    SttBaseUrl = $"http://127.0.0.1:{port}/v1",
                    SttApiKey = "xai-stt-key",
                    SttModel = "grok-voice-transcribe-2.0",
                    SttDiarize = true
                };
                var xaiText = await sttClient.TranscribeSlicesAsync(xaiSettings, [fakeM4a with { Offset = TimeSpan.Zero }], null, CancellationToken.None);
                AssertEqual("Bearer xai-stt-key", xaiAuth);
                AssertTrue(xaiBody is not null, "xAI body must be captured");
                var modelIdx = IndexOfFormField(xaiBody!, "model");
                var diarizeIdx = IndexOfFormField(xaiBody!, "diarize");
                var fileIdx = IndexOfFormField(xaiBody!, "file");
                AssertTrue(modelIdx >= 0 && diarizeIdx >= 0 && fileIdx > modelIdx && fileIdx > diarizeIdx,
                    $"xAI multipart must place file field last (model={modelIdx}, diarize={diarizeIdx}, file={fileIdx})");
                AssertEqual("xAI Grok voice transcript ok", xaiText);

                // 4. OpenRouter JSON Base64 input_audio + /audio/transcriptions/models discovery
                var orSettings = new AppSettings
                {
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US",
                    SttProvider = SttProvider.OpenRouter,
                    SttBaseUrl = $"http://127.0.0.1:{port}/api/v1",
                    SttApiKey = "or-stt-key",
                    SttModel = "openai/gpt-transcribe"
                };
                var orText = await sttClient.TranscribeSlicesAsync(orSettings, [fakeM4a with { Offset = TimeSpan.Zero }], null, CancellationToken.None);
                AssertEqual("Bearer or-stt-key", orAuth);
                AssertTrue(!string.IsNullOrWhiteSpace(orReferer), "OpenRouter request should include HTTP-Referer");
                AssertTrue(orBody is not null && orBody.Contains("\"input_audio\"") && orBody.Contains("\"format\":\"m4a\""),
                    "OpenRouter payload must send JSON input_audio with format=m4a");
                AssertEqual("OpenRouter audio transcript ok", orText);

                var orModels = await sttClient.TestConnectionAndListModelsAsync(orSettings, CancellationToken.None);
                AssertTrue(orModels.Success && orModels.Models.Contains("openai/gpt-transcribe") && orModels.Models.Contains("google/chirp-3"),
                    "OpenRouter STT models test should return discovered STT models");
            }
            finally
            {
                cts.Cancel();
                server.Stop();
                try { await serverTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            }
        });

        // 22. Security Hardening, STT HTML/Error Rejection, History Concurrency, Settings Backup & Same-Path Export
        await RunTest("Security Hardening, STT HTML/Error Rejection, History Concurrency & Settings Backup", async () =>
        {
            // A. Elevated apply target executable name & Windows directory boundary
            AssertTrue(InPlaceUpdateService.IsAllowedTargetExecutablePath(@"C:\traytext\TrayText.exe"), "TrayText.exe must be allowed");
            AssertTrue(InPlaceUpdateService.IsAllowedTargetExecutablePath(@"C:\traytext\TrayText-v1.0.9-win-x64-lite.exe"), "TrayText-*.exe Lite build must be allowed");
            AssertTrue(!InPlaceUpdateService.IsAllowedTargetExecutablePath(@"C:\traytext\notepad.exe"), "Non-TrayText .exe must be rejected");
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(winDir))
            {
                AssertTrue(!InPlaceUpdateService.IsAllowedTargetExecutablePath(Path.Combine(winDir, "System32", "TrayText.exe")),
                    "Windows system directory must be rejected even for TrayText.exe");
            }

            // B. UpdateService.IsSafeWebUrl enforces HTTPS in production while permitting loopback HTTP
            AssertTrue(UpdateService.IsSafeWebUrl("https://github.com/wwyywzh/TrayText"), "HTTPS allowed");
            AssertTrue(UpdateService.IsSafeWebUrl("http://127.0.0.1:18080/releases/latest"), "Loopback HTTP allowed for local tests");
            AssertTrue(!UpdateService.IsSafeWebUrl("http://example.com/TrayText.exe"), "Non-loopback plaintext HTTP must be rejected");

            // C. Dynamic AppUserAgent
            AssertTrue(ProxyHttpClientFactory.AppUserAgent.StartsWith("TrayText/", StringComparison.Ordinal),
                "AppUserAgent must start with TrayText/");

            // D. STT client rejects HTTP 200 HTML pages & embedded JSON errors
            var htmlPort = GetFreePort();
            using var htmlServer = new HttpListener();
            htmlServer.Prefixes.Add($"http://127.0.0.1:{htmlPort}/");
            htmlServer.Start();
            using var htmlCts = new CancellationTokenSource();
            var htmlTask = Task.Run(async () =>
            {
                while (!htmlCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await htmlServer.GetContextAsync(); }
                    catch { break; }

                    var body = "<!DOCTYPE html><html><body>SSO Login Required</body></html>";
                    var bytes = Encoding.UTF8.GetBytes(body);
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });

            try
            {
                var sttClient = new AudioTranscriptionClient();
                var dgHtmlSettings = new AppSettings
                {
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US",
                    SttProvider = SttProvider.Deepgram,
                    SttBaseUrl = $"http://127.0.0.1:{htmlPort}/v1",
                    SttApiKey = "dg-key"
                };
                var dgRes = await sttClient.TestConnectionAndListModelsAsync(dgHtmlSettings, CancellationToken.None);
                AssertTrue(!dgRes.Success, "Deepgram test must reject 200 HTML login page");

                var mistralHtmlSettings = new AppSettings
                {
                    ProxyMode = ProxyMode.Direct,
                    UiLanguage = "en-US",
                    SttProvider = SttProvider.Mistral,
                    SttBaseUrl = $"http://127.0.0.1:{htmlPort}/v1",
                    SttApiKey = "m-key"
                };
                var mistralRes = await sttClient.TestConnectionAndListModelsAsync(mistralHtmlSettings, CancellationToken.None);
                AssertTrue(!mistralRes.Success, "Mistral STT test must reject 200 HTML login page");

                var threwHtml = false;
                try { _ = AudioTranscriptionClient.ParseGenericTranscriptJson("<!DOCTYPE html><html>login</html>", TimeSpan.Zero, true); }
                catch (OpenAiClientException) { threwHtml = true; }
                AssertTrue(threwHtml, "ParseGenericTranscriptJson must reject 200 HTML");

                var threwEmbedded = false;
                try { _ = AudioTranscriptionClient.ParseGenericTranscriptJson("{\"error\":{\"message\":\"quota exceeded\"}}", TimeSpan.Zero, true); }
                catch (OpenAiClientException ex) { threwEmbedded = ex.Message.Contains("quota exceeded"); }
                AssertTrue(threwEmbedded, "ParseGenericTranscriptJson must throw on HTTP 200 embedded error");
            }
            finally
            {
                htmlCts.Cancel();
                htmlServer.Stop();
                try { await htmlTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            }

            // E. HistoryService concurrent RemoveAsync + AddRecordAsync preserves newly added record on disk
            var histDir = Path.Combine(Path.GetTempPath(), "TrayTextHistRace_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                using (var hist = new HistoryService(histDir))
                {
                    var r1 = await hist.AddRecordAsync(new HistoryEntry { Id = "id-1", InputText = "first", OutputText = "out-1" }, 20, true);
                    var r2 = await hist.AddRecordAsync(new HistoryEntry { Id = "id-2", InputText = "second", OutputText = "out-2" }, 20, true);
                    AssertTrue(r1.Success && r2.Success, "Seed history entries must succeed");

                    var removeTask = hist.RemoveAsync("id-1", persistHistory: true);
                    var addTask = hist.AddRecordAsync(new HistoryEntry { Id = "id-3", InputText = "third-concurrent", OutputText = "out-3" }, 20, true);
                    await Task.WhenAll(removeTask, addTask);
                    AssertTrue(removeTask.Result.Success && addTask.Result.Success, "Concurrent remove and add must succeed");
                }

                using (var verifyHist = new HistoryService(histDir))
                {
                    var reloaded = verifyHist.Load(20, true);
                    AssertTrue(reloaded.Any(e => e.Id == "id-3"), "Concurrently added id-3 must be persisted on disk");
                    AssertTrue(reloaded.Any(e => e.Id == "id-2"), "Existing id-2 must remain on disk");
                    AssertTrue(!reloaded.Any(e => e.Id == "id-1"), "Removed id-1 must not remain on disk");
                }
            }
            finally
            {
                if (Directory.Exists(histDir)) Directory.Delete(histDir, true);
            }

            // F. SettingsService backs up corrupted settings.json instead of silently losing it
            var corruptDir = Path.Combine(Path.GetTempPath(), "TrayTextCorruptCfg_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                Directory.CreateDirectory(corruptDir);
                var cfgSvc = new SettingsService(corruptDir);
                File.WriteAllText(cfgSvc.SettingsFilePath, "{corrupt json not valid");
                var fallback = cfgSvc.LoadSettings();
                AssertTrue(fallback is not null, "Corrupted settings must fall back safely");
                AssertTrue(!string.IsNullOrWhiteSpace(cfgSvc.LastLoadWarning), "LastLoadWarning must be populated");
                var backups = Directory.GetFiles(corruptDir, "settings.json.corrupt.*");
                AssertEqual(1, backups.Length, "Corrupted settings.json must be backed up before fallback");
            }
            finally
            {
                if (Directory.Exists(corruptDir)) Directory.Delete(corruptDir, true);
            }

            // G. Same-path WAV export in MeetingAudioRecorder succeeds without IOException
            var expDir = Path.Combine(Path.GetTempPath(), "TrayTextExportSame_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                Directory.CreateDirectory(expDir);
                var wavPath = Path.Combine(expDir, "sample.wav");
                using (var writer = new NAudio.Wave.WaveFileWriter(wavPath, new NAudio.Wave.WaveFormat(16000, 16, 2)))
                {
                    var samples = new byte[1600 * 4];
                    writer.Write(samples, 0, samples.Length);
                }

                await MeetingAudioRecorder.ExportAudioAsync(wavPath, wavPath, AudioExportMode.LosslessWav);
                AssertTrue(File.Exists(wavPath) && new FileInfo(wavPath).Length > 44,
                    "Same-path WAV export must overwrite safely via temp file");
            }
            finally
            {
                if (Directory.Exists(expDir)) Directory.Delete(expDir, true);
            }
        });

        // 23. Per-Provider OCR & STT Independent Config Persistence, DPAPI Encryption & Legacy Migration
        await RunTest("Per-Provider OCR & STT Config Persistence, DPAPI & Legacy Migration", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextPerProvider_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var settingsSvc = new SettingsService(tempDir);

                // A. Legacy flat settings.json without OcrProviderConfigs / SttProviderConfigs migrates cleanly
                var legacySettings = new AppSettings
                {
                    BaseUrl = "https://api.openai.com/v1",
                    ApiKey = "main-ai-secret-000",
                    Model = "gpt-4o-mini",
                    OcrProvider = OcrProvider.Mistral,
                    OcrBaseUrl = AppSettings.MistralBaseUrl,
                    OcrApiKey = "ocr-legacy-mistral-key",
                    OcrModel = "mistral-ocr-latest",
                    OcrCachedModels = ["mistral-ocr-latest", "pixtral-large-latest"],
                    SttProvider = SttProvider.Deepgram,
                    SttBaseUrl = AppSettings.DeepgramBaseUrl,
                    SttApiKey = "stt-legacy-deepgram-key",
                    SttModel = "nova-3",
                    SttCachedModels = ["nova-3", "nova-2"]
                };
                settingsSvc.SaveSettings(legacySettings);
                var migrated = settingsSvc.LoadSettings();
                AssertEqual("ocr-legacy-mistral-key", migrated.GetOcrProviderConfig(OcrProvider.Mistral).ApiKey,
                    "Legacy Mistral OCR key must migrate into OcrProviderConfigs");
                AssertEqual(string.Empty, migrated.GetOcrProviderConfig(OcrProvider.OpenRouter).ApiKey,
                    "Unconfigured OpenRouter OCR must return empty API key");
                AssertEqual("stt-legacy-deepgram-key", migrated.GetSttProviderConfig(SttProvider.Deepgram).ApiKey,
                    "Legacy Deepgram STT key must migrate into SttProviderConfigs");
                AssertEqual(string.Empty, migrated.GetSttProviderConfig(SttProvider.Mistral).ApiKey,
                    "Unconfigured Mistral STT must return empty API key");

                // B. Programmatic multi-provider switching + SaveSettings DPAPI encryption
                migrated.SwitchOcrProvider(OcrProvider.OpenRouter);
                AssertEqual(string.Empty, migrated.OcrApiKey, "Switching to unconfigured OpenRouter OCR clears top-level key");
                migrated.OcrApiKey = "ocr-openrouter-secret-222";
                migrated.OcrModel = "google/gemini-2.5-flash";
                migrated.OcrCachedModels = ["google/gemini-2.5-flash", "openai/gpt-4o-mini"];

                migrated.SwitchSttProvider(SttProvider.Mistral);
                AssertEqual(string.Empty, migrated.SttApiKey, "Switching to unconfigured Mistral STT clears top-level key");
                migrated.SttApiKey = "stt-mistral-secret-333";
                migrated.SttModel = "voxtral-mini-transcribe-3";
                migrated.SwitchSttProvider(SttProvider.Xai);
                AssertEqual(string.Empty, migrated.SttApiKey, "Switching to unconfigured xAI STT clears top-level key");
                migrated.SttApiKey = "stt-xai-secret-444";
                migrated.SttModel = "grok-voice-transcribe-2.0";

                settingsSvc.SaveSettings(migrated);

                var diskJson = File.ReadAllText(settingsSvc.SettingsFilePath);
                AssertTrue(!diskJson.Contains("ocr-legacy-mistral-key", StringComparison.Ordinal), "Mistral OCR key must not be plaintext on disk");
                AssertTrue(!diskJson.Contains("ocr-openrouter-secret-222", StringComparison.Ordinal), "OpenRouter OCR key must not be plaintext on disk");
                AssertTrue(!diskJson.Contains("stt-legacy-deepgram-key", StringComparison.Ordinal), "Deepgram STT key must not be plaintext on disk");
                AssertTrue(!diskJson.Contains("stt-mistral-secret-333", StringComparison.Ordinal), "Mistral STT key must not be plaintext on disk");
                AssertTrue(!diskJson.Contains("stt-xai-secret-444", StringComparison.Ordinal), "xAI STT key must not be plaintext on disk");

                var reloaded = settingsSvc.LoadSettings();
                AssertEqual("ocr-legacy-mistral-key", reloaded.GetOcrProviderConfig(OcrProvider.Mistral).ApiKey);
                AssertEqual("ocr-openrouter-secret-222", reloaded.GetOcrProviderConfig(OcrProvider.OpenRouter).ApiKey);
                AssertEqual(string.Empty, reloaded.GetOcrProviderConfig(OcrProvider.Custom).ApiKey);
                AssertEqual("stt-legacy-deepgram-key", reloaded.GetSttProviderConfig(SttProvider.Deepgram).ApiKey);
                AssertEqual("stt-mistral-secret-333", reloaded.GetSttProviderConfig(SttProvider.Mistral).ApiKey);
                AssertEqual("stt-xai-secret-444", reloaded.GetSttProviderConfig(SttProvider.Xai).ApiKey);
                AssertEqual(string.Empty, reloaded.GetSttProviderConfig(SttProvider.OpenRouter).ApiKey);

                // Clone must deep-copy provider dictionaries
                var cloned = reloaded.Clone();
                cloned.OcrProviderConfigs["Mistral"].ApiKey = "mutated";
                AssertEqual("ocr-legacy-mistral-key", reloaded.OcrProviderConfigs["Mistral"].ApiKey,
                    "Clone must deep-copy OcrProviderConfigs");

                // C. Clearing one provider's key removes/empties only that provider without touching others
                reloaded.SwitchSttProvider(SttProvider.Mistral);
                AssertEqual("stt-mistral-secret-333", reloaded.SttApiKey);
                reloaded.SttApiKey = string.Empty;
                reloaded.SttModel = AppSettings.GetDefaultSttModel(SttProvider.Mistral);
                reloaded.SttBaseUrl = AppSettings.GetDefaultSttBaseUrl(SttProvider.Mistral);
                reloaded.SttCachedModels = [];
                reloaded.SwitchSttProvider(SttProvider.Deepgram);
                AssertEqual("stt-legacy-deepgram-key", reloaded.SttApiKey, "Clearing Mistral must not affect Deepgram");
                settingsSvc.SaveSettings(reloaded);

                var afterClear = settingsSvc.LoadSettings();
                AssertEqual(string.Empty, afterClear.GetSttProviderConfig(SttProvider.Mistral).ApiKey,
                    "Cleared Mistral STT key must stay empty after reload");
                AssertEqual("stt-legacy-deepgram-key", afterClear.GetSttProviderConfig(SttProvider.Deepgram).ApiKey);
                AssertEqual("stt-xai-secret-444", afterClear.GetSttProviderConfig(SttProvider.Xai).ApiKey);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
            return Task.CompletedTask;
        });

        // 24. Local Stereo Channel-Split Transcription, Digital Silence Skip & Cross-Channel Bleed Suppression
        await RunTest("Local Stereo Channel Split, Digital Silence Skip & Cross-Channel Bleed Suppression", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextSplitBleed_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tempDir);
            try
            {
                // A. Stereo WAV with audio ONLY on Left channel (Right = digital silence) -> skips silent Right track
                var leftOnlyWav = Path.Combine(tempDir, "left-only.wav");
                using (var writer = new NAudio.Wave.WaveFileWriter(leftOnlyWav, new NAudio.Wave.WaveFormat(16000, 16, 2)))
                {
                    var samples = new short[16000 * 2]; // 1 second stereo
                    for (var i = 0; i < 16000; i++)
                    {
                        samples[i * 2] = (short)(Math.Sin(2 * Math.PI * 440 * i / 16000.0) * 12000); // Left active
                        samples[i * 2 + 1] = 0; // Right digital silence
                    }
                    var bytes = new byte[samples.Length * 2];
                    Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                    writer.Write(bytes, 0, bytes.Length);
                }

                var leftOnlyAtt = new AudioAttachment(leftOnlyWav, "left-only.wav", TimeSpan.FromSeconds(1), new FileInfo(leftOnlyWav).Length, 2, false);
                var leftOnlySlices = await MeetingAudioRecorder.PrepareTranscriptionSlicesAsync(
                    leftOnlyAtt, SttProvider.Mistral, CancellationToken.None, splitStereoChannels: true);
                AssertEqual(1, leftOnlySlices.Count, "Silent right track must be skipped during channel split");
                AssertEqual(AudioChannelRole.LocalMic, leftOnlySlices[0].ChannelRole, "Remaining slice must be LocalMic");
                AssertEqual(1, leftOnlySlices[0].Channels, "Split slice must be mono");

                // B. Stereo WAV with audio on BOTH channels -> splits into 2 mono slices (LocalMic + RemoteSpeaker)
                var bothWav = Path.Combine(tempDir, "both-active.wav");
                using (var writer = new NAudio.Wave.WaveFileWriter(bothWav, new NAudio.Wave.WaveFormat(16000, 16, 2)))
                {
                    var samples = new short[16000 * 2];
                    for (var i = 0; i < 16000; i++)
                    {
                        samples[i * 2] = (short)(Math.Sin(2 * Math.PI * 440 * i / 16000.0) * 10000);
                        samples[i * 2 + 1] = (short)(Math.Sin(2 * Math.PI * 880 * i / 16000.0) * 10000);
                    }
                    var bytes = new byte[samples.Length * 2];
                    Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                    writer.Write(bytes, 0, bytes.Length);
                }

                var bothAtt = new AudioAttachment(bothWav, "both-active.wav", TimeSpan.FromSeconds(1), new FileInfo(bothWav).Length, 2, false);
                var bothSlices = await MeetingAudioRecorder.PrepareTranscriptionSlicesAsync(
                    bothAtt, SttProvider.Mistral, CancellationToken.None, splitStereoChannels: true);
                AssertEqual(2, bothSlices.Count, "Dual active stereo must split into 2 mono slices");
                AssertEqual(AudioChannelRole.LocalMic, bothSlices[0].ChannelRole);
                AssertEqual(AudioChannelRole.RemoteSpeaker, bothSlices[1].ChannelRole);

                // B2. preferWav split keeps WAV slices (RIFF header)
                var bothWavSlices = await MeetingAudioRecorder.PrepareTranscriptionSlicesAsync(
                    bothAtt, SttProvider.Custom, CancellationToken.None, splitStereoChannels: true, preferWav: true);
                AssertEqual(2, bothWavSlices.Count, "preferWav split must still produce both channel slices");
                AssertTrue(bothWavSlices.All(s => s.Format == "wav" && s.MimeType == "audio/wav" &&
                                                  s.FileName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)),
                    "preferWav split slices must stay WAV instead of AAC/M4A");
                AssertTrue(bothWavSlices.All(s => s.Bytes.Length > 44 && s.Bytes[0] == 'R' && s.Bytes[1] == 'I' &&
                                                  s.Bytes[2] == 'F' && s.Bytes[3] == 'F'),
                    "preferWav WAV slices must carry a RIFF header");

                var directWavSlice = await MeetingAudioRecorder.PrepareTranscriptionSlicesAsync(
                    bothAtt, SttProvider.Custom, CancellationToken.None, splitStereoChannels: false, preferWav: true);
                AssertEqual(1, directWavSlice.Count, "Non-split WAV upload must produce one slice");
                AssertEqual("wav", directWavSlice[0].Format);
                AssertEqual("audio/wav", directWavSlice[0].MimeType);

                // C. End-to-end mock HTTP Mistral split transcription + bleed suppression + OpenRouter flat-text labeling
                var port = GetFreePort();
                using var server = new HttpListener();
                server.Prefixes.Add($"http://127.0.0.1:{port}/");
                server.Start();
                using var serverCts = new CancellationTokenSource();
                var capturedMistralBodies = new List<string>();

                var serverTask = Task.Run(async () =>
                {
                    while (!serverCts.IsCancellationRequested)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await server.GetContextAsync(); }
                        catch { break; }

                        using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        var body = await sr.ReadToEndAsync();
                        var path = ctx.Request.Url!.AbsolutePath;
                        string respJson;

                        if (path.StartsWith("/mistral", StringComparison.OrdinalIgnoreCase))
                        {
                            lock (capturedMistralBodies) capturedMistralBodies.Add(body);
                            if (body.Contains("me-part-", StringComparison.OrdinalIgnoreCase))
                            {
                                // Mic captured both speaker bleed at 5.2s and real user reply at 12.0s
                                respJson = """
                                {
                                  "segments": [
                                    {"start": 5.2, "end": 8.3, "text": "我们下周三下午两点开评审会，大家提前准备好方案"},
                                    {"start": 12.0, "end": 14.5, "text": "收到，我明天上午把设计文档发群里。"}
                                  ]
                                }
                                """;
                            }
                            else
                            {
                                // Remote speaker track with two distinct attendees
                                respJson = """
                                {
                                  "segments": [
                                    {"start": 5.0, "end": 8.4, "speaker_id": "speaker_0", "text": "我们下周三下午两点开评审会，请大家提前准备好方案。"},
                                    {"start": 8.8, "end": 11.2, "speaker_id": "speaker_1", "text": "没问题，我来同步前端和后端测试进度。"}
                                  ]
                                }
                                """;
                            }
                        }
                        else
                        {
                            // OpenRouter flat-text response
                            var isMe = body.Contains(Convert.ToBase64String(Encoding.ASCII.GetBytes("ME-AUDIO")), StringComparison.Ordinal);
                            respJson = isMe
                                ? "{\"text\":\"I will handle the deployment tonight.\"}"
                                : "{\"text\":\"Great, let me know once the build is live.\"}";
                        }

                        var outBytes = Encoding.UTF8.GetBytes(respJson);
                        ctx.Response.ContentType = "application/json; charset=utf-8";
                        await ctx.Response.OutputStream.WriteAsync(outBytes);
                        ctx.Response.Close();
                    }
                });

                try
                {
                    var sttClient = new AudioTranscriptionClient();
                    var mistralSettings = new AppSettings
                    {
                        ProxyMode = ProxyMode.Direct,
                        UiLanguage = "zh-CN",
                        SttProvider = SttProvider.Mistral,
                        SttBaseUrl = $"http://127.0.0.1:{port}/mistral/v1",
                        SttApiKey = "mistral-key",
                        SttModel = "voxtral-mini-transcribe-3",
                        SttDiarize = true,
                        SttLocalChannelSplit = true,
                        SttSuppressBleed = true
                    };

                    var transcript = await sttClient.TranscribeSlicesAsync(mistralSettings, bothSlices, null, CancellationToken.None);
                    AssertEqual(2, capturedMistralBodies.Count, "Mistral should receive 2 split-track requests");
                    AssertTrue(!capturedMistralBodies[0].Contains("name=diarize", StringComparison.Ordinal) &&
                               !capturedMistralBodies[0].Contains("name=\"diarize\"", StringComparison.Ordinal),
                        "LocalMic split track should skip diarize=true");
                    AssertTrue(capturedMistralBodies[0].Contains("timestamp_granularities", StringComparison.Ordinal),
                        "LocalMic split track must still request segment timestamps for chronological merge");
                    AssertTrue(capturedMistralBodies[1].Contains("diarize", StringComparison.Ordinal),
                        "RemoteSpeaker split track must send diarize=true");

                    var lines = transcript.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                    AssertEqual(3, lines.Length, "Bleed mic segment at 00:05 must be suppressed, leaving 3 chronological lines: " + transcript);
                    AssertTrue(lines[0].StartsWith("[00:05] 对方 1:", StringComparison.Ordinal), "Line 1 must be Remote 1: " + lines[0]);
                    AssertTrue(lines[1].StartsWith("[00:08] 对方 2:", StringComparison.Ordinal), "Line 2 must be Remote 2: " + lines[1]);
                    AssertTrue(lines[2].StartsWith("[00:12] 我:", StringComparison.Ordinal), "Line 3 must be Me: " + lines[2]);

                    // With SttSuppressBleed = false, the bleed line must be preserved
                    mistralSettings.SttSuppressBleed = false;
                    var rawTranscript = await sttClient.TranscribeSlicesAsync(mistralSettings, bothSlices, null, CancellationToken.None);
                    var rawLines = rawTranscript.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                    AssertEqual(4, rawLines.Length, "With bleed suppression disabled, all 4 utterances must be kept");

                    // OpenRouter flat-text channel-split labeling
                    var orSettings = new AppSettings
                    {
                        ProxyMode = ProxyMode.Direct,
                        UiLanguage = "en-US",
                        SttProvider = SttProvider.OpenRouter,
                        SttBaseUrl = $"http://127.0.0.1:{port}/openrouter/v1",
                        SttApiKey = "or-key",
                        SttModel = "openai/gpt-transcribe",
                        SttDiarize = true,
                        SttLocalChannelSplit = true,
                        SttSuppressBleed = true
                    };
                    var orSlices = new List<AudioChunkSlice>
                    {
                        new(Encoding.ASCII.GetBytes("ME-AUDIO"), "me-part-01.wav", "wav", "audio/wav", 1, TimeSpan.Zero, AudioChannelRole.LocalMic),
                        new(Encoding.ASCII.GetBytes("REMOTE-AUDIO"), "remote-part-01.wav", "wav", "audio/wav", 1, TimeSpan.Zero, AudioChannelRole.RemoteSpeaker)
                    };
                    var orTranscript = await sttClient.TranscribeSlicesAsync(orSettings, orSlices, null, CancellationToken.None);
                    AssertTrue(orTranscript.Contains("Me: I will handle the deployment tonight.", StringComparison.Ordinal),
                        "OpenRouter LocalMic must be labeled Me: " + orTranscript);
                    AssertTrue(orTranscript.Contains("Remote: Great, let me know once the build is live.", StringComparison.Ordinal),
                        "OpenRouter RemoteSpeaker must be labeled Remote: " + orTranscript);
                }
                finally
                {
                    serverCts.Cancel();
                    server.Stop();
                    try { await serverTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                }

                // D. Direct SuppressCrossChannelBleed edge cases (English bleed, short Chinese backchannel, time gap, double-talk)
                var utterances = new List<AudioTranscriptionClient.TranscriptUtterance>
                {
                    new(TimeSpan.FromSeconds(2.0), TimeSpan.FromSeconds(5.5), AudioChannelRole.RemoteSpeaker, "Remote 1",
                        "Let's schedule the design review for Wednesday afternoon."),
                    new(TimeSpan.FromSeconds(2.2), TimeSpan.FromSeconds(5.6), AudioChannelRole.LocalMic, "Me",
                        "Let's schedule design review for Wednesday afternoon"), // English acoustic bleed -> DROP
                    new(TimeSpan.FromSeconds(4.0), TimeSpan.FromSeconds(4.5), AudioChannelRole.LocalMic, "Me",
                        "好的"), // Short backchannel during remote speech -> KEEP
                    new(TimeSpan.FromSeconds(15.0), TimeSpan.FromSeconds(18.0), AudioChannelRole.LocalMic, "Me",
                        "Let's schedule the design review for Wednesday afternoon."), // Repeated 10s later -> KEEP
                    new(TimeSpan.FromSeconds(20.0), TimeSpan.FromSeconds(24.0), AudioChannelRole.RemoteSpeaker, "对方 1",
                        "请大家把测试报告发到群里"),
                    new(TimeSpan.FromSeconds(20.5), TimeSpan.FromSeconds(24.0), AudioChannelRole.LocalMic, "我",
                        "我这边已经把新版本打包好了") // Genuine double-talk -> KEEP
                };

                var cleaned = AudioTranscriptionClient.SuppressCrossChannelBleed(utterances);
                AssertEqual(5, cleaned.Count, "Only the 1 overlapping acoustic bleed utterance should be suppressed");
                AssertTrue(cleaned.Any(u => u.Text == "好的"), "Short backchannel must be preserved");
                AssertTrue(cleaned.Any(u => u.Start == TimeSpan.FromSeconds(15.0)), "Later genuine repetition must be preserved");
                AssertTrue(cleaned.Any(u => u.Text == "我这边已经把新版本打包好了"), "Genuine simultaneous double-talk must be preserved");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        });

        // 25. Review-2 Hardening: External Stereo Guard, Untimestamped Bleed Safety, Strict /models JSON, Targeted 400 Retry & Ciphertext Cleanup
        await RunTest("Review-2 Hardening: External Stereo, Untimestamped Bleed, Strict /models & Targeted Retry", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextRev2_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tempDir);
            try
            {
                // A. External stereo audio must have UseMultiChannel=false; TrayText recording must have UseMultiChannel=true
                var wavPath = Path.Combine(tempDir, "ext-stereo.wav");
                using (var writer = new NAudio.Wave.WaveFileWriter(wavPath, new NAudio.Wave.WaveFormat(16000, 16, 2)))
                {
                    var bytes = new byte[16000 * 4];
                    writer.Write(bytes, 0, bytes.Length);
                }
                var extStereo = new AudioAttachment(wavPath, "ext-stereo.wav", TimeSpan.FromSeconds(1), new FileInfo(wavPath).Length, 2, IsTemporaryRecording: false);
                var extSlices = await MeetingAudioRecorder.PrepareTranscriptionSlicesAsync(extStereo, SttProvider.Deepgram, CancellationToken.None);
                AssertEqual(1, extSlices.Count);
                AssertEqual(false, extSlices[0].UseMultiChannel, "External stereo file must NOT enable Deepgram multichannel=true");

                var recStereo = extStereo with { IsTemporaryRecording = true };
                var recSlices = await MeetingAudioRecorder.PrepareTranscriptionSlicesAsync(recStereo, SttProvider.Deepgram, CancellationToken.None);
                AssertEqual(true, recSlices[0].UseMultiChannel, "TrayText dual-channel recording MUST enable Deepgram multichannel=true");

                // B. 5.1 surround audio (6ch) must never be split with FL/FR only and must safely downmix without throwing
                var surroundPath = Path.Combine(tempDir, "surround-6ch.wav");
                using (var writer = new NAudio.Wave.WaveFileWriter(surroundPath, new NAudio.Wave.WaveFormat(16000, 16, 6)))
                {
                    var bytes = new byte[1600 * 12];
                    writer.Write(bytes, 0, bytes.Length);
                }
                var surroundAtt = new AudioAttachment(surroundPath, "surround-6ch.wav", TimeSpan.FromMilliseconds(100), new FileInfo(surroundPath).Length, 6, IsTemporaryRecording: false);
                var surroundSlices = await MeetingAudioRecorder.PrepareTranscriptionSlicesAsync(surroundAtt, SttProvider.Mistral, CancellationToken.None, splitStereoChannels: true);
                AssertEqual(1, surroundSlices.Count, "6ch surround must bypass 2ch stereo splitter");
                AssertEqual(AudioChannelRole.Mixed, surroundSlices[0].ChannelRole);

                // C. Untimestamped long blocks (e.g. OpenRouter flat text) must NEVER be dropped by SuppressCrossChannelBleed
                var untimestamped = new List<AudioTranscriptionClient.TranscriptUtterance>
                {
                    new(TimeSpan.Zero, TimeSpan.FromSeconds(1), AudioChannelRole.RemoteSpeaker, "对方",
                        "我们今天主要讨论架构设计评审、接口规范、测试计划、发布排期和性能优化方案，大家先把各自负责模块的进度同步一下。", HasTimestamp: false),
                    new(TimeSpan.Zero, TimeSpan.FromSeconds(1), AudioChannelRole.LocalMic, "我",
                        "我们今天讨论接口规范和测试计划。", HasTimestamp: false)
                };
                var keptUntimestamped = AudioTranscriptionClient.SuppressCrossChannelBleed(untimestamped);
                AssertEqual(2, keptUntimestamped.Count, "Untimestamped long blocks must NOT be dropped by cross-channel bleed filter");

                // D. Unsorted timestamped utterances passed directly to SuppressCrossChannelBleed still filter bleed accurately
                var unsorted = new List<AudioTranscriptionClient.TranscriptUtterance>
                {
                    new(TimeSpan.FromSeconds(20.0), TimeSpan.FromSeconds(24.0), AudioChannelRole.RemoteSpeaker, "对方 1", "这是后面一段正常的远端发言内容"),
                    new(TimeSpan.FromSeconds(5.2), TimeSpan.FromSeconds(8.0), AudioChannelRole.LocalMic, "我", "请大家明天上午十点准时参加评审会议"),
                    new(TimeSpan.FromSeconds(5.0), TimeSpan.FromSeconds(8.1), AudioChannelRole.RemoteSpeaker, "对方 1", "请大家明天上午十点准时参加评审会议。")
                };
                var cleanedUnsorted = AudioTranscriptionClient.SuppressCrossChannelBleed(unsorted);
                AssertEqual(2, cleanedUnsorted.Count, "Unsorted timestamped bleed must still be suppressed");

                // E. Strict STT /models JSON validation + targeted 400/422 retry guard
                var port = GetFreePort();
                using var server = new HttpListener();
                server.Prefixes.Add($"http://127.0.0.1:{port}/");
                server.Start();
                using var serverCts = new CancellationTokenSource();
                var badModelRequestCount = 0;
                var diarizeFallbackCount = 0;

                var serverTask = Task.Run(async () =>
                {
                    while (!serverCts.IsCancellationRequested)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await server.GetContextAsync(); }
                        catch { break; }

                        var path = ctx.Request.Url!.AbsolutePath;
                        if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
                        {
                            // Valid JSON but NOT a model list (no data/models array)
                            var b = Encoding.UTF8.GetBytes("{\"status\":\"ok\",\"message\":\"hello\"}");
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.OutputStream.WriteAsync(b);
                            ctx.Response.Close();
                        }
                        else if (path.StartsWith("/badmodel/", StringComparison.OrdinalIgnoreCase))
                        {
                            Interlocked.Increment(ref badModelRequestCount);
                            var b = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"Model 'nonexistent-model' not found\"}}");
                            ctx.Response.StatusCode = 400;
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.OutputStream.WriteAsync(b);
                            ctx.Response.Close();
                        }
                        else if (path.StartsWith("/nodiarize/", StringComparison.OrdinalIgnoreCase))
                        {
                            var attempt = Interlocked.Increment(ref diarizeFallbackCount);
                            if (attempt == 1)
                            {
                                var b = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"Parameter 'diarize' is not supported for this model\"}}");
                                ctx.Response.StatusCode = 400;
                                ctx.Response.ContentType = "application/json";
                                await ctx.Response.OutputStream.WriteAsync(b);
                                ctx.Response.Close();
                            }
                            else
                            {
                                var b = Encoding.UTF8.GetBytes("{\"text\":\"Fallback succeeded cleanly\"}");
                                ctx.Response.StatusCode = 200;
                                ctx.Response.ContentType = "application/json";
                                await ctx.Response.OutputStream.WriteAsync(b);
                                ctx.Response.Close();
                            }
                        }
                        else
                        {
                            ctx.Response.StatusCode = 404;
                            ctx.Response.Close();
                        }
                    }
                });

                try
                {
                    var sttClient = new AudioTranscriptionClient();
                    var modelsSettings = new AppSettings
                    {
                        ProxyMode = ProxyMode.Direct,
                        UiLanguage = "en-US",
                        SttProvider = SttProvider.Mistral,
                        SttBaseUrl = $"http://127.0.0.1:{port}/v1",
                        SttApiKey = "k"
                    };
                    var testRes = await sttClient.TestConnectionAndListModelsAsync(modelsSettings, CancellationToken.None);
                    AssertTrue(!testRes.Success, "STT /models test must reject unrelated 200 JSON like {\"status\":\"ok\"}");

                    var dummySlice = new AudioChunkSlice([1, 2, 3, 4], "a.wav", "wav", "audio/wav", 1, TimeSpan.Zero);

                    // Unrelated 400 (model not found) must NOT blindly re-upload 3 times!
                    var badModelSettings = new AppSettings
                    {
                        ProxyMode = ProxyMode.Direct,
                        UiLanguage = "en-US",
                        SttProvider = SttProvider.Mistral,
                        SttBaseUrl = $"http://127.0.0.1:{port}/badmodel/v1",
                        SttApiKey = "k",
                        SttModel = "nonexistent-model",
                        SttDiarize = true
                    };
                    var threwBadModel = false;
                    try { _ = await sttClient.TranscribeSingleSliceAsync(badModelSettings, dummySlice, CancellationToken.None); }
                    catch (OpenAiClientException) { threwBadModel = true; }
                    AssertTrue(threwBadModel, "Invalid model 400 must throw");
                    AssertEqual(1, badModelRequestCount, "Unrelated 400 must NOT re-upload audio multiple times");

                    // Explicit unsupported 'diarize' 400 SHOULD downgrade once and succeed
                    var noDiarizeSettings = new AppSettings
                    {
                        ProxyMode = ProxyMode.Direct,
                        UiLanguage = "en-US",
                        SttProvider = SttProvider.Mistral,
                        SttBaseUrl = $"http://127.0.0.1:{port}/nodiarize/v1",
                        SttApiKey = "k",
                        SttModel = "voxtral-mini-transcribe-3",
                        SttDiarize = true
                    };
                    var fallbackText = await sttClient.TranscribeSingleSliceAsync(noDiarizeSettings, dummySlice, CancellationToken.None);
                    AssertEqual("Fallback succeeded cleanly", fallbackText);
                    AssertEqual(2, diarizeFallbackCount, "Explicit unsupported diarize error should retry once without diarize");
                }
                finally
                {
                    serverCts.Cancel();
                    server.Stop();
                    try { await serverTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        });

        // 26. v1.0.13: Unlimited RecordingHistoryService, Cross-Account UAC Staging & STT "does not support" Downgrade
        await RunTest("v1.0.13 Unlimited Recording History, UAC Staging & STT Downgrade", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayText_RecHistTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // 26a. Unlimited (> 20) persistent recordings + DPAPI encryption + rename + transcript/summary + delete
                var recConfigDir = Path.Combine(tempDir, "cfg");
                using (var svc = new RecordingHistoryService(recConfigDir))
                {
                    svc.Load();
                    for (var i = 1; i <= 25; i++)
                    {
                        var srcAudio = Path.Combine(tempDir, $"src-{i}.m4a");
                        await File.WriteAllBytesAsync(srcAudio, Encoding.UTF8.GetBytes($"FAKE-AUDIO-DATA-{i:D2}"));
                        var (res, entry) = await svc.SaveRecordedFileAsync(
                            srcAudio,
                            $"Weekly Sync #{i}",
                            TimeSpan.FromSeconds(60 + i),
                            channels: 2,
                            isDualRoleStereo: true);
                        AssertTrue(res.Success && entry is not null, $"Recording #{i} save failed: {res.ErrorMessage}");
                        AssertTrue(svc.AudioFileExists(entry!), $"Recording #{i} audio file must exist permanently");
                    }

                    AssertEqual(25, svc.Count, "Recording history must NOT be capped at 20 entries");

                    var target = svc.GetAll().First(e => e.Title == "Weekly Sync #25");
                    var renameRes = await svc.RenameAsync(target.Id, "2026 Q4 产品评审会");
                    AssertTrue(renameRes.Success, "RenameAsync should succeed");

                    var contentRes = await svc.UpdateContentAsync(
                        target.Id,
                        transcriptText: "[我]: 确认 v1.0.13 发布计划。",
                        summaryText: "会议纪要：确定上线永久会议录音历史页签。",
                        summaryActionName: "总结",
                        model: "gpt-4o-mini");
                    AssertTrue(contentRes.Success, "UpdateContentAsync should succeed");

                    // Verify recordings.dat is DPAPI encrypted (no plaintext leakage)
                    var rawIndex = await File.ReadAllTextAsync(svc.IndexFilePath);
                    AssertTrue(rawIndex.StartsWith("dpapi:", StringComparison.Ordinal), "recordings.dat must be DPAPI encrypted");
                    AssertTrue(!rawIndex.Contains("产品评审会", StringComparison.Ordinal), "recordings.dat must not contain plaintext title");
                    AssertTrue(!rawIndex.Contains("永久会议录音", StringComparison.Ordinal), "recordings.dat must not contain plaintext summary");
                }

                // Reload in a fresh service instance
                using (var reloaded = new RecordingHistoryService(recConfigDir))
                {
                    var loaded = reloaded.Load();
                    AssertEqual(25, loaded.Count, "All 25 recordings must persist across reload");

                    var renamedMatch = reloaded.Search("产品评审会");
                    AssertEqual(1, renamedMatch.Count, "Search must find renamed meeting title");
                    AssertEqual("2026 Q4 产品评审会", renamedMatch[0].Title);
                    AssertTrue(renamedMatch[0].TranscriptText.Contains("v1.0.13", StringComparison.Ordinal), "Transcript must persist");
                    AssertTrue(renamedMatch[0].SummaryText.Contains("永久会议录音", StringComparison.Ordinal), "Summary must persist");
                    AssertEqual("总结", renamedMatch[0].SummaryActionName);
                    AssertTrue(reloaded.AudioFileExists(renamedMatch[0]), "Audio file must still exist after reload");

                    var summarySearch = reloaded.Search("永久会议录音");
                    AssertEqual(1, summarySearch.Count, "Search must match summary text");

                    var pathBeforeDelete = reloaded.ResolveAudioPath(renamedMatch[0]);
                    var delRes = await reloaded.RemoveAsync(renamedMatch[0].Id, deleteAudioFile: true);
                    AssertTrue(delRes.Success, "RemoveAsync should succeed");
                    AssertEqual(24, reloaded.Count, "Count should drop to 24 after deleting one entry");
                    AssertTrue(!File.Exists(pathBeforeDelete), "Explicit delete should remove audio file from disk");
                }

                // Path traversal checks & EffectiveDualRoleStereo semantics
                AssertTrue(RecordingHistoryService.IsSafeAudioFileName("recording-20261226-01.m4a"), "Simple filename should be allowed");
                AssertTrue(!RecordingHistoryService.IsSafeAudioFileName("../evil.m4a"), "Parent traversal must be blocked");
                AssertTrue(!RecordingHistoryService.IsSafeAudioFileName("sub\\evil.m4a"), "Backslash path must be blocked");
                AssertTrue(!RecordingHistoryService.IsSafeAudioFileName("sub/evil.m4a"), "Forward slash path must be blocked");
                AssertTrue(!RecordingHistoryService.IsSafeAudioFileName(@"C:\evil.m4a"), "Rooted path must be blocked");

                var persistedDual = new AudioAttachment("a.m4a", "Meeting", TimeSpan.FromSeconds(10), 100, 2, IsTemporaryRecording: false, RecordingId: "abc", IsDualRoleStereo: true);
                var legacyTempDual = new AudioAttachment("b.m4a", "Meeting", TimeSpan.FromSeconds(10), 100, 2, IsTemporaryRecording: true);
                var externalStereo = new AudioAttachment("c.mp3", "Podcast", TimeSpan.FromSeconds(10), 100, 2, IsTemporaryRecording: false, RecordingId: null, IsDualRoleStereo: false);
                AssertTrue(persistedDual.EffectiveDualRoleStereo, "Persisted TrayText dual-role stereo must enable dual-role channel split");
                AssertTrue(legacyTempDual.EffectiveDualRoleStereo, "Legacy temporary stereo must enable dual-role channel split");
                AssertTrue(!externalStereo.EffectiveDualRoleStereo, "External stereo must NOT enable dual-role channel split");

                // 26b. InPlaceUpdateService cross-account UAC staging & target path validation
                AssertTrue(
                    InPlaceUpdateService.IsValidElevatedStagingPath(@"C:\Users\alice\AppData\Local\TrayText\.traytext-update-staging\TrayText.exe"),
                    "Cross-account user fallback staging path must be accepted");
                AssertTrue(
                    !InPlaceUpdateService.IsValidElevatedStagingPath(@"C:\Temp\TrayText.exe"),
                    "Arbitrary temp staging path must be rejected");
                AssertTrue(
                    !InPlaceUpdateService.IsValidElevatedStagingPath(@"C:\Users\alice\AppData\Local\TrayText\.traytext-update-staging\..\evil.exe"),
                    "Traversal out of staging dir must be rejected");
                AssertTrue(
                    InPlaceUpdateService.IsAllowedTargetExecutablePath(@"C:\traytext\TrayText.exe"),
                    "Standard C:\\traytext\\TrayText.exe target must be allowed");
                AssertTrue(
                    InPlaceUpdateService.IsAllowedTargetExecutablePath(@"C:\traytext\TrayText-v1.0.12.exe"),
                    "Versioned TrayText-*.exe target must be allowed");
                AssertTrue(
                    !InPlaceUpdateService.IsAllowedTargetExecutablePath(@"C:\traytext\notepad.exe"),
                    "Non-TrayText executable target must be rejected");
                AssertTrue(
                    !InPlaceUpdateService.IsAllowedTargetExecutablePath(@"C:\Windows\System32\TrayText.exe"),
                    "Windows directory target must be rejected");

                // 26c. STT "does not support" phrasing triggers targeted downgrade retry
                var port = GetFreePort();
                var attempts = 0;
                var retryOmittedDiarize = false;
                using var server = new HttpListener();
                server.Prefixes.Add($"http://127.0.0.1:{port}/");
                server.Start();
                using var cts = new CancellationTokenSource();
                var serverTask = Task.Run(async () =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await server.GetContextAsync(); }
                        catch { break; }

                        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        var body = await reader.ReadToEndAsync();
                        var n = Interlocked.Increment(ref attempts);

                        ctx.Response.ContentType = "application/json";
                        if (n == 1 && body.Contains("diarize", StringComparison.OrdinalIgnoreCase))
                        {
                            ctx.Response.StatusCode = 400;
                            var err = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"This model does not support 'diarize' parameter.\"}}");
                            await ctx.Response.OutputStream.WriteAsync(err);
                        }
                        else
                        {
                            if (n == 2)
                            {
                                retryOmittedDiarize = !body.Contains("diarize", StringComparison.OrdinalIgnoreCase);
                            }
                            ctx.Response.StatusCode = 200;
                            var ok = Encoding.UTF8.GetBytes("{\"text\":\"Does-not-support downgrade ok\"}");
                            await ctx.Response.OutputStream.WriteAsync(ok);
                        }
                        ctx.Response.Close();
                    }
                });

                try
                {
                    var slice = new AudioChunkSlice([1, 2, 3, 4], "slice26.wav", "wav", "audio/wav", 1, TimeSpan.Zero);
                    var stt = new AudioTranscriptionClient();
                    var sttSettings = new AppSettings
                    {
                        ProxyMode = ProxyMode.Direct,
                        UiLanguage = "en-US",
                        SttProvider = SttProvider.Mistral,
                        SttBaseUrl = $"http://127.0.0.1:{port}/v1",
                        SttApiKey = "k",
                        SttModel = "voxtral-mini-transcribe-3",
                        SttDiarize = true
                    };
                    var text = await stt.TranscribeSingleSliceAsync(sttSettings, slice, CancellationToken.None);
                    AssertEqual("Does-not-support downgrade ok", text);
                    AssertEqual(2, attempts, "'does not support' error must downgrade and retry once");
                    AssertTrue(retryOmittedDiarize, "Retry request must omit diarize field");
                }
                finally
                {
                    cts.Cancel();
                    server.Stop();
                    try { await serverTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        });

        // 27. v1.0.13 Review Fixes: RecordingHistory Atomicity & Backup, Elevated Staging Boundary & Restored Transcript Dedup
        await RunTest("v1.0.13 Review Fixes: RecordingHistory Atomicity, Staging Boundary & Transcript Dedup", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayText_RecFixTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // 27a. Corrupt recordings.dat backup + LastLoadWarning
                var corruptCfgDir = Path.Combine(tempDir, "corrupt-cfg");
                Directory.CreateDirectory(corruptCfgDir);
                var corruptIndexPath = Path.Combine(corruptCfgDir, "recordings.dat");
                await File.WriteAllTextAsync(corruptIndexPath, "not-dpapi-corrupt-payload");

                using (var corruptSvc = new RecordingHistoryService(corruptCfgDir))
                {
                    var loaded = corruptSvc.Load();
                    AssertEqual(0, loaded.Count, "Corrupt recordings index must load as empty list");
                    AssertTrue(!string.IsNullOrWhiteSpace(corruptSvc.LastLoadWarning), "Corrupt recordings index must set LastLoadWarning");
                    var backups = Directory.GetFiles(corruptCfgDir, "recordings.dat.corrupt.*");
                    AssertTrue(backups.Length >= 1, "Corrupt recordings.dat must be backed up before recovery");
                }

                // 27b. Atomic consistency & SaveRecordedFileAsync source preservation when recordings.dat is locked
                var lockCfgDir = Path.Combine(tempDir, "lock-cfg");
                using (var lockSvc = new RecordingHistoryService(lockCfgDir))
                {
                    lockSvc.Load();
                    var src1 = Path.Combine(tempDir, "rec1.wav");
                    await File.WriteAllBytesAsync(src1, Encoding.UTF8.GetBytes("AUDIO-1"));
                    var (res1, entry1) = await lockSvc.SaveRecordedFileAsync(src1, "Meeting One", TimeSpan.FromSeconds(30), 2, isDualRoleStereo: true);
                    AssertTrue(res1.Success && entry1 is not null, "Initial SaveRecordedFileAsync should succeed");
                    AssertTrue(!File.Exists(src1), "Temp source audio should be cleaned up after SaveRecordedFileAsync succeeds");
                    var persistedAudio1 = lockSvc.ResolveAudioPath(entry1!);
                    AssertTrue(File.Exists(persistedAudio1), "Persisted audio must exist");

                    using (var fileLock = new FileStream(lockSvc.IndexFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        var renameFail = await lockSvc.RenameAsync(entry1!.Id, "Should Not Persist");
                        AssertTrue(!renameFail.Success, "RenameAsync must fail when recordings.dat is locked");
                        AssertEqual("Meeting One", lockSvc.GetById(entry1.Id)!.Title, "Failed RenameAsync must not mutate in-memory title");

                        var removeFail = await lockSvc.RemoveAsync(entry1.Id, deleteAudioFile: true);
                        AssertTrue(!removeFail.Success, "RemoveAsync must fail when recordings.dat is locked");
                        AssertEqual(1, lockSvc.Count, "Failed RemoveAsync must not remove in-memory entry");
                        AssertTrue(File.Exists(persistedAudio1), "Failed RemoveAsync must not delete audio file");

                        var src2 = Path.Combine(tempDir, "rec2.wav");
                        await File.WriteAllBytesAsync(src2, Encoding.UTF8.GetBytes("AUDIO-2"));
                        var beforeFiles = Directory.GetFiles(lockSvc.RecordingsDirectory).Length;
                        var (saveFail, entry2) = await lockSvc.SaveRecordedFileAsync(src2, "Meeting Two", TimeSpan.FromSeconds(15), 2, isDualRoleStereo: true);
                        AssertTrue(!saveFail.Success && entry2 is null, "SaveRecordedFileAsync must fail when recordings.dat is locked");
                        AssertTrue(File.Exists(src2), "Failed SaveRecordedFileAsync must preserve sourceAudioPath for fallback");
                        AssertEqual(beforeFiles, Directory.GetFiles(lockSvc.RecordingsDirectory).Length, "Failed SaveRecordedFileAsync must not leave orphan file in recordings dir");

                        var clearFail = await lockSvc.ClearAsync(deleteAudioFiles: true);
                        AssertTrue(!clearFail.Success, "ClearAsync must fail when recordings.dat is locked");
                        AssertEqual(1, lockSvc.Count, "Failed ClearAsync must keep in-memory entries");
                        AssertTrue(File.Exists(persistedAudio1), "Failed ClearAsync must not delete audio files");
                    }

                    // Write dummy .tmp and verify ClearAsync deletes both index and .tmp
                    await File.WriteAllTextAsync(lockSvc.IndexFilePath + ".tmp", "stale-tmp");
                    var clearOk = await lockSvc.ClearAsync(deleteAudioFiles: true);
                    AssertTrue(clearOk.Success, "ClearAsync should succeed once lock is released");
                    AssertEqual(0, lockSvc.Count);
                    AssertTrue(!File.Exists(lockSvc.IndexFilePath), "ClearAsync must remove recordings.dat");
                    AssertTrue(!File.Exists(lockSvc.IndexFilePath + ".tmp"), "ClearAsync must remove stale recordings.dat.tmp");
                    AssertTrue(!File.Exists(persistedAudio1), "ClearAsync must remove persisted audio file");
                }

                // 27c. Tightened IsValidElevatedStagingPath boundary checks
                var currentUserStagingDir = InPlaceUpdateService.GetUserFallbackStagingDirectory();
                AssertTrue(
                    InPlaceUpdateService.IsValidElevatedStagingPath(Path.Combine(currentUserStagingDir, "TrayText.exe")),
                    "Direct child inside current user fallback staging dir must be accepted");
                AssertTrue(
                    !InPlaceUpdateService.IsValidElevatedStagingPath(Path.Combine(currentUserStagingDir, "sub", "TrayText.exe")),
                    "Nested subfolder inside current user fallback staging dir must be rejected");
                AssertTrue(
                    !InPlaceUpdateService.IsValidElevatedStagingPath(@"\\attacker\share\Users\alice\AppData\Local\TrayText\.traytext-update-staging\TrayText.exe"),
                    "UNC staging path must be rejected");
                AssertTrue(
                    !InPlaceUpdateService.IsValidElevatedStagingPath(@"D:\tmp\AppData\Local\TrayText\.traytext-update-staging\TrayText.exe"),
                    "Non-Users-root drive path must be rejected");
                AssertTrue(
                    !InPlaceUpdateService.IsValidElevatedStagingPath(@"C:\Users\alice\fake\AppData\Local\TrayText\.traytext-update-staging\TrayText.exe"),
                    "Nested folder under user profile must be rejected");
                AssertTrue(
                    !InPlaceUpdateService.IsValidElevatedStagingPath(@"C:\Users\alice\AppData\Local\TrayText\.traytext-update-staging\sub\TrayText.exe"),
                    "Nested subfolder inside staging dir must be rejected");
                AssertTrue(
                    !InPlaceUpdateService.IsValidElevatedStagingPath(@"C:\Users\alice\AppData\Local\TrayText\.traytext-update-staging\TrayText.bat"),
                    "Non-executable staging extension must be rejected");

                // 27d. BuildInputWithTranscript deduplication (including edited pre-filled transcript)
                var transcriptSample = "[Me]: Ship v1.0.14 today.";
                AssertEqual(
                    transcriptSample,
                    MainWindow.BuildInputWithTranscript(transcriptSample, null, transcriptSample),
                    "Identical InputTextBox and cached transcript must not duplicate transcript");
                AssertEqual(
                    "[Me]: Edited transcript.",
                    MainWindow.BuildInputWithTranscript("[Me]: Edited transcript.", null, transcriptSample, preferInputAsTranscript: true),
                    "Edited pre-filled transcript must not append original cached transcript");
                AssertEqual(
                    "Focus on action items\n\n" + transcriptSample,
                    MainWindow.BuildInputWithTranscript("Focus on action items", null, transcriptSample),
                    "Custom instruction should prepend cached transcript once");

                // 27e. End-to-end RunActionAsync on restored recording with existing transcript must NOT re-call STT or duplicate transcript
                await RunOnStaThread(() =>
                {
                    var uiDir = Path.Combine(tempDir, "ui-dedup");
                    Directory.CreateDirectory(uiDir);
                    var settingsSvc = new SettingsService(uiDir);
                    using var histSvc = new HistoryService(uiDir);
                    using var recSvc = new RecordingHistoryService(uiDir);
                    recSvc.Load();

                    var recAudio = Path.Combine(tempDir, "restored.wav");
                    using (var writer = new NAudio.Wave.WaveFileWriter(recAudio, new NAudio.Wave.WaveFormat(16000, 16, 2)))
                    {
                        writer.Write(new byte[1600 * 4], 0, 1600 * 4);
                    }

                    var (saveOk, savedEntry) = recSvc.SaveRecordedFileAsync(recAudio, "Restored Sync", TimeSpan.FromSeconds(12), 2, isDualRoleStereo: true)
                        .GetAwaiter().GetResult();
                    AssertTrue(saveOk.Success && savedEntry is not null, "Recording setup should succeed");

                    const string originalTranscript = "[Me]: UniqueMarkerTranscriptLine123";
                    recSvc.UpdateContentAsync(savedEntry!.Id, originalTranscript, "Old Summary", "Summarize", "gpt-4o-mini")
                        .GetAwaiter().GetResult();

                    var port = GetFreePort();
                    var sttCalls = 0;
                    var chatBodies = new List<string>();
                    using var server = new HttpListener();
                    server.Prefixes.Add($"http://127.0.0.1:{port}/");
                    server.Start();
                    using var serverCts = new CancellationTokenSource();
                    var serverTask = Task.Run(async () =>
                    {
                        while (!serverCts.IsCancellationRequested)
                        {
                            HttpListenerContext ctx;
                            try { ctx = await server.GetContextAsync(); }
                            catch { break; }

                            var path = ctx.Request.Url!.AbsolutePath;
                            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                            var reqBody = await reader.ReadToEndAsync();

                            if (path.StartsWith("/stt/", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Increment(ref sttCalls);
                                ctx.Response.StatusCode = 500;
                                ctx.Response.Close();
                            }
                            else if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                            {
                                lock (chatBodies) { chatBodies.Add(reqBody); }
                                ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                                var sse = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"Translated OK\"}}]}\n\ndata: [DONE]\n\n");
                                await ctx.Response.OutputStream.WriteAsync(sse);
                                ctx.Response.Close();
                            }
                            else
                            {
                                ctx.Response.StatusCode = 404;
                                ctx.Response.Close();
                            }
                        }
                    });

                    try
                    {
                        var settings = new AppSettings
                        {
                            BaseUrl = $"http://127.0.0.1:{port}/ai/v1",
                            ApiKey = "k",
                            Model = "gpt-4o-mini",
                            SttProvider = SttProvider.Mistral,
                            SttBaseUrl = $"http://127.0.0.1:{port}/stt/v1",
                            SttApiKey = "stt-k",
                            SttModel = "voxtral-mini-transcribe-3",
                            ProxyMode = ProxyMode.Direct,
                            UiLanguage = "en-US",
                            HistoryRetentionDays = 30,
                            PersistHistory = false
                        };
                        var actions = TextAction.CreateDefaults();
                        using var ai = new OpenAiCompatibleClient();
                        var updSvc = new UpdateService();

                        var win = new MainWindow(settingsSvc, histSvc, ai, updSvc, settings, actions, recSvc);
                        win.RestoreRecordingEntry(savedEntry);

                        var runMethod = typeof(MainWindow).GetMethod("RunActionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                        var runTask = (Task)runMethod.Invoke(win, [actions[0]])!;
                        while (!runTask.IsCompleted)
                        {
                            PumpDispatcher();
                            Thread.Sleep(15);
                        }
                        runTask.GetAwaiter().GetResult();

                        AssertEqual(0, sttCalls, "Non-STT action on restored recording with cached transcript must NOT re-call STT API");
                        AssertEqual(1, chatBodies.Count, "Main AI chat endpoint should be called once");
                        var firstIdx = chatBodies[0].IndexOf("UniqueMarkerTranscriptLine123", StringComparison.Ordinal);
                        var lastIdx = chatBodies[0].LastIndexOf("UniqueMarkerTranscriptLine123", StringComparison.Ordinal);
                        AssertTrue(firstIdx >= 0 && firstIdx == lastIdx, "Restored transcript must appear exactly once in AI prompt");
                        AssertEqual("Translated OK", recSvc.GetById(savedEntry.Id)!.SummaryText, "SummaryText must update with new action output");
                        AssertEqual(originalTranscript, recSvc.GetById(savedEntry.Id)!.TranscriptText, "Cached TranscriptText must remain preserved");

                        // Edit restored pre-filled transcript and verify unedited cached transcript is NOT appended
                        ((TextBox)win.FindName("InputTextBox")).Text = "[Me]: EditedMarkerTranscript456";
                        var editRunTask = (Task)runMethod.Invoke(win, [actions[0]])!;
                        while (!editRunTask.IsCompleted)
                        {
                            PumpDispatcher();
                            Thread.Sleep(15);
                        }
                        editRunTask.GetAwaiter().GetResult();

                        AssertEqual(0, sttCalls, "Edited restored transcript must still NOT re-call STT API");
                        AssertEqual(2, chatBodies.Count, "Second AI chat call should complete");
                        AssertTrue(chatBodies[1].Contains("EditedMarkerTranscript456", StringComparison.Ordinal), "Edited transcript must be sent to AI");
                        AssertTrue(!chatBodies[1].Contains("UniqueMarkerTranscriptLine123", StringComparison.Ordinal), "Unedited cached transcript must NOT be duplicated alongside edited transcript");

                        // Replacing the pre-filled transcript with a short instruction must still include the cached transcript
                        AssertTrue(!MainWindow.IsTranscriptDerivedInput("只提取行动项", originalTranscript),
                            "Short instruction must not be mistaken for an edited transcript");
                        AssertTrue(!MainWindow.IsTranscriptDerivedInput("Extract action items only", originalTranscript),
                            "English instruction must not be mistaken for an edited transcript");
                        AssertTrue(MainWindow.IsTranscriptDerivedInput("[Me]: EditedMarkerTranscript456", originalTranscript),
                            "Comparable-length edited transcript must still be recognized as transcript-derived");
                        ((TextBox)win.FindName("InputTextBox")).Text = "Action items";
                        var instructionRunTask = (Task)runMethod.Invoke(win, [actions[0]])!;
                        while (!instructionRunTask.IsCompleted)
                        {
                            PumpDispatcher();
                            Thread.Sleep(15);
                        }
                        instructionRunTask.GetAwaiter().GetResult();

                        AssertEqual(0, sttCalls, "Short instruction with cached transcript must still NOT re-call STT API");
                        AssertEqual(3, chatBodies.Count, "Third AI chat call should complete");
                        AssertTrue(chatBodies[2].Contains("Action items", StringComparison.Ordinal),
                            "Short instruction must be sent to AI");
                        AssertTrue(chatBodies[2].Contains("UniqueMarkerTranscriptLine123", StringComparison.Ordinal),
                            "Cached transcript must be appended when input was replaced by a short instruction");

                        win.PrepareForExit();
                        win.Close();
                    }
                    finally
                    {
                        serverCts.Cancel();
                        server.Stop();
                        try { serverTask.Wait(TimeSpan.FromSeconds(3)); } catch { }
                    }
                });
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        });

        // 28. Email/Meeting Summary Templates, Legacy Upgrade Action Seeding & Unified Upload/Paste UI
        await RunTest("Email & Meeting Summary Templates, Upgrade Action Seeding & Unified Upload/Paste UI", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var defaults = TextAction.CreateDefaults("zh-CN");
                var emailAction = defaults.First(a => a.Id == TextAction.EmailSummaryActionId);
                var meetingAction = defaults.First(a => a.Id == TextAction.MeetingSummaryActionId);
                AssertTrue(emailAction.Prompt.Contains("时间线", StringComparison.Ordinal), "Email summary prompt must emphasize timeline order");
                AssertTrue(meetingAction.Prompt.Contains("姓名", StringComparison.Ordinal) &&
                           meetingAction.Prompt.Contains("对方一", StringComparison.Ordinal),
                    "Meeting summary prompt must instruct inferring real speaker names instead of keeping 对方一/对方二 placeholders");

                // Simulate legacy user config: 4 old actions + empty SeededBuiltInActionIds
                var svc = new SettingsService(tempDir);
                var legacySettings = new AppSettings { UiLanguage = "zh-CN", Model = "gpt-4o" };
                svc.SaveSettings(legacySettings);
                var legacyActions = defaults.Take(4).ToList();
                svc.SaveActions(legacyActions);

                var loadedSettings = svc.LoadSettings();
                var upgradedActions = svc.LoadActions(loadedSettings);
                AssertEqual(6, upgradedActions.Count, "Upgrading legacy actions.json must append email-summary and meeting-summary");
                AssertTrue(upgradedActions.Any(a => a.Id == TextAction.EmailSummaryActionId), "Upgraded actions must include email-summary");
                AssertTrue(upgradedActions.Any(a => a.Id == TextAction.MeetingSummaryActionId), "Upgraded actions must include meeting-summary");
                AssertTrue(loadedSettings.SeededBuiltInActionIds.Contains(TextAction.EmailSummaryActionId, StringComparer.OrdinalIgnoreCase),
                    "SeededBuiltInActionIds must record email-summary");
                AssertTrue(loadedSettings.SeededBuiltInActionIds.Contains(TextAction.MeetingSummaryActionId, StringComparer.OrdinalIgnoreCase),
                    "SeededBuiltInActionIds must record meeting-summary");

                // Verify user deleting an upgraded action stays deleted across restarts
                upgradedActions.RemoveAll(a => a.Id == TextAction.EmailSummaryActionId);
                svc.SaveActions(upgradedActions);
                var reloadedSettings = svc.LoadSettings();
                var afterDeleteActions = svc.LoadActions(reloadedSettings);
                AssertEqual(5, afterDeleteActions.Count, "Deleted upgraded action must NOT be re-added on subsequent launches");
                AssertTrue(!afterDeleteActions.Any(a => a.Id == TextAction.EmailSummaryActionId), "email-summary must remain deleted");

                // Verify unified media filter & MainWindow Upload/Paste labels on STA
                L.SetLanguage("zh-CN");
                var zhFilter = L.Get("Main.MediaFileDialogFilter");
                AssertTrue(zhFilter.Contains("*.png", StringComparison.OrdinalIgnoreCase) &&
                           zhFilter.Contains("*.m4a", StringComparison.OrdinalIgnoreCase) &&
                           zhFilter.Contains("*.mp3", StringComparison.OrdinalIgnoreCase),
                    "Unified upload dialog filter must include both image and audio extensions");

                await RunOnStaThread(() =>
                {
                    var histSvc = new HistoryService(tempDir);
                    var recSvc = new RecordingHistoryService(tempDir);
                    using var ai = new OpenAiCompatibleClient();
                    var updSvc = new UpdateService();
                    var win = new MainWindow(svc, histSvc, ai, updSvc, reloadedSettings, afterDeleteActions, recSvc);

                    var uploadLabel = (TextBlock)win.FindName("UploadFileLabel");
                    var pasteLabel = (TextBlock)win.FindName("PasteInputLabel");
                    AssertEqual("上传", uploadLabel.Text, "Upload button label must be 上传 in zh-CN");
                    AssertEqual("粘贴", pasteLabel.Text, "Paste button label must be 粘贴 in zh-CN");
                    AssertTrue(win.FindName("PasteImageButton") is null, "PasteImageButton must not exist separately");

                    L.SetLanguage("en-US");
                    typeof(MainWindow).GetMethod("ApplyLocalization", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(win, null);
                    AssertEqual("Upload", uploadLabel.Text, "Upload button label must be Upload in en-US");
                    AssertEqual("Paste", pasteLabel.Text, "Paste button label must be Paste in en-US");

                    win.PrepareForExit();
                    win.Close();
                    L.SetLanguage("zh-CN");
                });
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        });

        // 29. Color-Themed Top-Left Window Icon, Setup Logo & Live Color Theme Sync
        await RunTest("Color-Themed Top-Left Window Icon & Live Color Theme Sync", () => RunOnStaThread(() =>
        {
            static (byte B, byte G, byte R, byte A) SamplePixel(BitmapSource bmp, int x, int y)
            {
                var px = new byte[4];
                bmp.CopyPixels(new Int32Rect(x, y, 1, 1), px, 4, 0);
                return (px[0], px[1], px[2], px[3]);
            }

            var monoBmp = (BitmapSource)ThemeService.GetThemedAppIconImageSource(AppColorTheme.Monochrome, dark: false);
            var amberBmp = (BitmapSource)ThemeService.GetThemedAppIconImageSource(AppColorTheme.Amber, dark: false);
            var azureBmp = (BitmapSource)ThemeService.GetThemedAppIconImageSource(AppColorTheme.Azure, dark: false);
            var emeraldBmp = (BitmapSource)ThemeService.GetThemedAppIconImageSource(AppColorTheme.Emerald, dark: false);
            var roseBmp = (BitmapSource)ThemeService.GetThemedAppIconImageSource(AppColorTheme.Rose, dark: false);

            AssertEqual(AppColorTheme.Monochrome, new AppSettings().ColorTheme, "Default AppSettings.ColorTheme must be Monochrome");
            AssertEqual(64, monoBmp.PixelWidth, "Monochrome icon width must be 64px");
            AssertEqual(64, amberBmp.PixelWidth, "Themed icon width must be 64px");
            AssertEqual(64, amberBmp.PixelHeight, "Themed icon height must be 64px");

            // Sample top-left background region inside rounded square (away from arrows at y=21.5/42.5)
            var monoPx = SamplePixel(monoBmp, 10, 8);
            var amberPx = SamplePixel(amberBmp, 10, 8);
            var azurePx = SamplePixel(azureBmp, 10, 8);
            var emeraldPx = SamplePixel(emeraldBmp, 10, 8);
            var rosePx = SamplePixel(roseBmp, 10, 8);
            AssertTrue(monoPx.A > 200 && Math.Abs(monoPx.R - monoPx.G) <= 10 && Math.Abs(monoPx.G - monoPx.B) <= 10 && monoPx.R < 100,
                $"Monochrome icon must be neutral dark charcoal (got R={monoPx.R}, G={monoPx.G}, B={monoPx.B})");
            AssertTrue(amberPx.A > 200 && amberPx.R > amberPx.B, $"Amber icon must have warm red/amber dominance (got R={amberPx.R}, B={amberPx.B})");
            AssertTrue(azurePx.A > 200 && azurePx.B > azurePx.R, $"Azure icon must have blue dominance (got R={azurePx.R}, B={azurePx.B})");
            AssertTrue(emeraldPx.A > 200 && emeraldPx.G > emeraldPx.R && emeraldPx.G > emeraldPx.B, $"Emerald icon must have green dominance (got R={emeraldPx.R}, G={emeraldPx.G}, B={emeraldPx.B})");
            AssertTrue(rosePx.A > 200 && rosePx.R > rosePx.G && rosePx.R > rosePx.B, $"Rose icon must have rose/red dominance (got R={rosePx.R}, G={rosePx.G}, B={rosePx.B})");

            var origColor = ThemeService.CurrentColorTheme;

            // Live sync across open MainWindow, ApiSetupWindow & SettingsWindow cancel revert
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                ThemeService.ApplyColorTheme(AppColorTheme.Amber);
                var svc = new SettingsService(tempDir);
                var histSvc = new HistoryService(tempDir);
                var recSvc = new RecordingHistoryService(tempDir);
                var settings = new AppSettings { ColorTheme = AppColorTheme.Amber, Model = "gpt-4o" };
                var actions = TextAction.CreateDefaults("zh-CN");
                using var ai = new OpenAiCompatibleClient();
                var updSvc = new UpdateService();

                var win = new MainWindow(svc, histSvc, ai, updSvc, settings, actions, recSvc);
                AssertTrue(ReferenceEquals(win.Icon, ThemeService.GetThemedAppIconImageSource(AppColorTheme.Amber, ThemeService.IsDark)),
                    "MainWindow.Icon must initialize with Amber themed icon");

                var setup = new ApiSetupWindow(settings, ai);
                var logo = (Image)setup.FindName("AppLogoImage");
                AssertTrue(ReferenceEquals(logo.Source, ThemeService.GetThemedAppIconImageSource(AppColorTheme.Amber, ThemeService.IsDark)),
                    "ApiSetupWindow logo must match Amber themed icon");

                ThemeService.ApplyColorTheme(AppColorTheme.Violet);
                AssertTrue(ReferenceEquals(logo.Source, ThemeService.GetThemedAppIconImageSource(AppColorTheme.Violet, ThemeService.IsDark)),
                    "ApiSetupWindow logo must update live when ColorTheme changes to Violet");

                setup.Close();
                win.PrepareForExit();
                win.Close();
            }
            finally
            {
                ThemeService.ApplyColorTheme(origColor);
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }));

        // 30. Proxy Connectivity Test (Unreachable, Mock OK, 407 Auth Fail, Probe URI & Settings UI)
        await RunTest("Proxy Connectivity Test & SettingsWindow Proxy Test UI", async () =>
        {
            // A. BypassProxyOnLocal=true with loopback BaseUrl must NOT probe loopback directly when testing Custom proxy
            var customBypassSettings = new AppSettings
            {
                ProxyMode = ProxyMode.Custom,
                BypassProxyOnLocal = true,
                BaseUrl = "http://127.0.0.1:11434/v1"
            };
            var resolvedProbe = ProxyHttpClientFactory.ResolveProbeUri(customBypassSettings);
            AssertTrue(!resolvedProbe.IsLoopback, $"Custom proxy probe URI must not bypass via loopback (got {resolvedProbe})");

            // B. Unreachable proxy port fails cleanly at TCP stage
            var deadPort = GetFreePort();
            var deadSettings = new AppSettings
            {
                ProxyMode = ProxyMode.Custom,
                ProxyProtocol = ProxyProtocol.Http,
                ProxyHost = "127.0.0.1",
                ProxyPort = deadPort,
                UiLanguage = "en-US"
            };
            var deadResult = await ProxyHttpClientFactory.TestProxyAsync(
                deadSettings,
                CancellationToken.None,
                new Uri("http://example.invalid/ping"));
            AssertTrue(!deadResult.Success && deadResult.Message.Contains(deadPort.ToString(), StringComparison.Ordinal),
                "Unreachable proxy must report failure with host/port: " + deadResult.Message);

            // Explicit proxy URL without a port (e.g. socks5://host) must be rejected cleanly
            var noPortSettings = new AppSettings
            {
                ProxyMode = ProxyMode.Custom,
                ProxyHost = "socks5://127.0.0.1",
                UiLanguage = "en-US"
            };
            var noPortResult = await ProxyHttpClientFactory.TestProxyAsync(
                noPortSettings,
                CancellationToken.None,
                new Uri("http://example.invalid/ping"));
            AssertTrue(!noPortResult.Success && noPortResult.Message.Contains("port", StringComparison.OrdinalIgnoreCase),
                "Explicit proxy URL without port must return a validation error: " + noPortResult.Message);

            var normalizedSocksUri = ProxyHttpClientFactory.BuildProxyUri(new AppSettings
            {
                ProxyMode = ProxyMode.Custom,
                ProxyHost = "socks5h://127.0.0.1:1080"
            });
            AssertEqual("socks5", normalizedSocksUri.Scheme, "socks5h address should normalize to socks5 scheme");
            AssertEqual(1080, normalizedSocksUri.Port);

            // C. Mock HTTP proxy returning 200 OK, 407 Auth Required, then 502 Gateway Error
            var proxyPort = GetFreePort();
            using var mockProxy = new HttpListener();
            mockProxy.Prefixes.Add($"http://127.0.0.1:{proxyPort}/");
            mockProxy.Start();
            var reqCount = 0;
            using var proxyCts = new CancellationTokenSource();
            var proxyTask = Task.Run(async () =>
            {
                while (!proxyCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await mockProxy.GetContextAsync(); }
                    catch { break; }

                    var idx = Interlocked.Increment(ref reqCount);
                    ctx.Response.StatusCode = idx == 1 ? 200 : idx == 2 ? 407 : 502;
                    ctx.Response.Close();
                }
            });

            try
            {
                var okSettings = new AppSettings
                {
                    ProxyMode = ProxyMode.Custom,
                    ProxyProtocol = ProxyProtocol.Http,
                    ProxyHost = "127.0.0.1",
                    ProxyPort = proxyPort,
                    BypassProxyOnLocal = false,
                    UiLanguage = "en-US"
                };

                var okResult = await ProxyHttpClientFactory.TestProxyAsync(
                    okSettings,
                    CancellationToken.None,
                    new Uri("http://example.invalid/ping"));
                AssertTrue(okResult.Success && okResult.Message.Contains("200", StringComparison.Ordinal),
                    "Reachable mock proxy returning 200 must succeed: " + okResult.Message);

                var authFailResult = await ProxyHttpClientFactory.TestProxyAsync(
                    okSettings,
                    CancellationToken.None,
                    new Uri("http://example.invalid/ping"));
                AssertTrue(!authFailResult.Success && authFailResult.Message.Contains("407", StringComparison.Ordinal),
                    "Proxy returning 407 must report auth failure: " + authFailResult.Message);

                var gatewayFailResult = await ProxyHttpClientFactory.TestProxyAsync(
                    okSettings,
                    CancellationToken.None,
                    new Uri("http://example.invalid/ping"));
                AssertTrue(!gatewayFailResult.Success && gatewayFailResult.Message.Contains("502", StringComparison.Ordinal),
                    "Proxy returning 502 must report gateway forwarding failure: " + gatewayFailResult.Message);
            }
            finally
            {
                proxyCts.Cancel();
                mockProxy.Stop();
                try { proxyTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            }

            // D. SettingsWindow UI localization & invalid port validation
            await RunOnStaThread(() =>
            {
                var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextTests_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                try
                {
                    L.SetLanguage("zh-CN");
                    var settings = new AppSettings
                    {
                        ProxyMode = ProxyMode.Custom,
                        ProxyHost = "127.0.0.1",
                        ProxyPort = 7890,
                        UiLanguage = "zh-CN"
                    };
                    var actions = TextAction.CreateDefaults("zh-CN");
                    using var ai = new OpenAiCompatibleClient();
                    var updSvc = new UpdateService();
                    var histSvc = new HistoryService(tempDir);

                    var sw = new SettingsWindow(settings, actions, ai, updSvc, histSvc, "1.0.17", initialSectionIndex: SettingsWindow.SectionProxy);
                    var testProxyBtn = (Button)sw.FindName("TestProxyButton");
                    var proxyResultText = (TextBlock)sw.FindName("ProxyTestResultText");
                    AssertEqual("测试代理", testProxyBtn.Content?.ToString(), "TestProxyButton must localize in zh-CN");

                    ((TextBox)sw.FindName("ProxyPortTextBox")).Text = "99999";
                    var clickMethod = typeof(SettingsWindow).GetMethod("TestProxyButton_Click", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    clickMethod.Invoke(sw, [testProxyBtn, new RoutedEventArgs()]);
                    AssertEqual(Visibility.Visible, proxyResultText.Visibility, "ProxyTestResultText must show validation error");
                    AssertEqual(L.Get("Settings.ProxyPortInvalid"), proxyResultText.Text, "Invalid port must report ProxyPortInvalid");

                    sw.Close();
                }
                finally
                {
                    L.SetLanguage("zh-CN");
                    if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                }
            });
        });

        // 31. Transcribing a Persisted Meeting Recording Must Not Duplicate a Text History Entry
        await RunTest("Recording Transcription Stored Only in Recording History", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var port = GetFreePort();
                using var server = new HttpListener();
                server.Prefixes.Add($"http://127.0.0.1:{port}/");
                server.Start();
                using var cts = new CancellationTokenSource();
                var sttCalls = 0;
                var serverTask = Task.Run(async () =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await server.GetContextAsync(); }
                        catch { break; }

                        var path = ctx.Request.Url!.AbsolutePath;
                        if (path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase))
                        {
                            var call = Interlocked.Increment(ref sttCalls);
                            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                            {
                                _ = await reader.ReadToEndAsync();
                            }

                            var text = call == 1
                                ? "Persisted recording transcript"
                                : "External audio transcript";
                            var resp = $$"""{"segments":[{"start":0.0,"end":1.5,"speaker_id":"speaker_0","text":"{{text}}"}]}""";
                            var bytes = Encoding.UTF8.GetBytes(resp);
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.OutputStream.WriteAsync(bytes);
                            ctx.Response.Close();
                        }
                        else
                        {
                            ctx.Response.StatusCode = 404;
                            ctx.Response.Close();
                        }
                    }
                });

                try
                {
                    await RunOnStaThread(() =>
                    {
                        static void WriteActiveStereoWav(string path)
                        {
                            using var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(16000, 16, 2));
                            var samples = new short[16000 * 2];
                            for (var i = 0; i < 16000; i++)
                            {
                                samples[i * 2] = (short)(Math.Sin(2 * Math.PI * 440 * i / 16000.0) * 10000);
                                samples[i * 2 + 1] = (short)(Math.Sin(2 * Math.PI * 880 * i / 16000.0) * 10000);
                            }
                            var bytes = new byte[samples.Length * 2];
                            Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                            writer.Write(bytes, 0, bytes.Length);
                        }

                        var settingsSvc = new SettingsService(tempDir);
                        using var histSvc = new HistoryService(tempDir);
                        using var recSvc = new RecordingHistoryService(tempDir);
                        recSvc.Load();

                        var recAudio = Path.Combine(tempDir, "meeting.wav");
                        WriteActiveStereoWav(recAudio);
                        var (saveOk, savedEntry) = recSvc.SaveRecordedFileAsync(
                            recAudio,
                            "Recording STT Dedup",
                            TimeSpan.FromSeconds(1),
                            channels: 2,
                            isDualRoleStereo: true).GetAwaiter().GetResult();
                        AssertTrue(saveOk.Success && savedEntry is not null, "Recording setup should succeed");

                        var externalAudio = Path.Combine(tempDir, "external.wav");
                        WriteActiveStereoWav(externalAudio);

                        var settings = new AppSettings
                        {
                            BaseUrl = $"http://127.0.0.1:{port}/ai/v1",
                            ApiKey = "k",
                            Model = "gpt-4o-mini",
                            SttProvider = SttProvider.Mistral,
                            SttBaseUrl = $"http://127.0.0.1:{port}/stt/v1",
                            SttApiKey = "stt-k",
                            SttModel = "voxtral-mini-transcribe-3",
                            SttDiarize = false,
                            SttLocalChannelSplit = false,
                            SttSuppressBleed = false,
                            ProxyMode = ProxyMode.Direct,
                            UiLanguage = "en-US",
                            HistoryRetentionDays = 30,
                            PersistHistory = true
                        };
                        var actions = TextAction.CreateDefaults("en-US");
                        using var ai = new OpenAiCompatibleClient();
                        var updSvc = new UpdateService();
                        var win = new MainWindow(settingsSvc, histSvc, ai, updSvc, settings, actions, recSvc);
                        var runMethod = typeof(MainWindow).GetMethod("RunActionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                        var sttAction = TextAction.CreateAudioTranscribeAction(isEnglish: false);

                        // A. Persisted recording: transcript is written back to RecordingHistory, not duplicated in text History
                        win.RestoreRecordingEntry(savedEntry!);
                        var firstTask = (Task)runMethod.Invoke(win, [sttAction])!;
                        while (!firstTask.IsCompleted)
                        {
                            PumpDispatcher();
                            Thread.Sleep(15);
                        }
                        firstTask.GetAwaiter().GetResult();

                        var updated = recSvc.GetById(savedEntry!.Id)!;
                        AssertTrue(updated.TranscriptText.Contains("Persisted recording transcript", StringComparison.Ordinal),
                            "Recording entry must persist the transcript, got: " + updated.TranscriptText);
                        AssertEqual(0, histSvc.Count,
                            "Transcribing a persisted recording must not create a duplicate text history entry");
                        AssertEqual(1, Interlocked.CompareExchange(ref sttCalls, 0, 0),
                            "Persisted recording transcription should call STT exactly once");

                        // B. External/temporary audio without a RecordingId must still be saved to text History
                        win.ClearAttachedAudio();
                        win.SetAttachedAudio(new AudioAttachment(
                            externalAudio,
                            "External.wav",
                            TimeSpan.FromSeconds(1),
                            new FileInfo(externalAudio).Length,
                            2,
                            IsTemporaryRecording: false));
                        var secondTask = (Task)runMethod.Invoke(win, [sttAction])!;
                        while (!secondTask.IsCompleted)
                        {
                            PumpDispatcher();
                            Thread.Sleep(15);
                        }
                        secondTask.GetAwaiter().GetResult();

                        AssertEqual(1, histSvc.Count,
                            "Transcribing non-persistent audio must still create a text history entry");
                        AssertTrue(histSvc.GetAll()[0].OutputText.Contains("External audio transcript", StringComparison.Ordinal),
                            "Text history must contain the external audio transcript");

                        win.PrepareForExit();
                        win.Close();
                    });
                }
                finally
                {
                    cts.Cancel();
                    server.Stop();
                    try { await serverTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        });

        // 32. Meeting Audio Playback State Machine & Attached Audio Bar Controls
        await RunTest("Meeting Audio Playback State Machine & Attached Audio Bar Controls", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "TrayTextTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // A. Service state machine with fake playback backend
                var audioFile = Path.Combine(tempDir, "playback.wav");
                File.WriteAllBytes(audioFile, [0x52, 0x49, 0x46, 0x46]);
                var engine = new FakeAudioPlaybackEngine { Duration = TimeSpan.FromSeconds(58) };
                using (var service = new AudioPlaybackService(engine))
                {
                    var stateEvents = 0;
                    string? lastFailure = null;
                    service.StateChanged += (_, _) => stateEvents++;
                    service.PlaybackFailed += (_, msg) => lastFailure = msg;

                    service.SetSource(audioFile);
                    AssertTrue(service.HasSource, "SetSource must record the attached audio path");
                    AssertEqual(AudioPlaybackState.Stopped, service.State);
                    AssertTrue(stateEvents >= 1, "SetSource should notify UI state change");

                    service.Play();
                    AssertEqual(AudioPlaybackState.Playing, service.State);
                    AssertEqual(1, engine.OpenCount, "First Play must open the audio file");
                    AssertEqual(1, engine.PlayCount, "First Play must start the backend");
                    AssertEqual(audioFile, engine.OpenedPath);

                    service.Play();
                    AssertEqual(1, engine.PlayCount, "Play while already playing must be a no-op");

                    service.Pause();
                    AssertEqual(AudioPlaybackState.Paused, service.State);
                    AssertEqual(1, engine.PauseCount);

                    service.Play();
                    AssertEqual(AudioPlaybackState.Playing, service.State);
                    AssertEqual(1, engine.OpenCount, "Resuming after Pause must not reopen the file");
                    AssertEqual(2, engine.PlayCount);

                    engine.Position = TimeSpan.FromSeconds(12);
                    AssertEqual(TimeSpan.FromSeconds(12), service.Position);

                    // Seeking while playing / paused delegates to the engine and clamps to duration
                    service.Seek(TimeSpan.FromSeconds(25));
                    AssertEqual(1, engine.SeekCount);
                    AssertEqual(TimeSpan.FromSeconds(25), engine.LastSeekPosition);
                    AssertEqual(TimeSpan.FromSeconds(25), service.Position);
                    service.Seek(TimeSpan.FromSeconds(999));
                    AssertEqual(TimeSpan.FromSeconds(58), service.Position, "Seek beyond duration must clamp to the end");
                    service.Seek(TimeSpan.FromSeconds(-5));
                    AssertEqual(TimeSpan.Zero, service.Position, "Negative seek must clamp to zero");

                    service.Stop();
                    AssertEqual(AudioPlaybackState.Stopped, service.State);
                    AssertTrue(engine.IsClosed, "Stop must close the backend to release the audio file handle");
                    AssertEqual(TimeSpan.Zero, service.Position, "Stopped playback position must reset to zero");

                    // Seeking while stopped stores a pending position that Play applies after Open
                    service.Seek(TimeSpan.FromSeconds(20));
                    AssertEqual(AudioPlaybackState.Stopped, service.State);
                    AssertEqual(TimeSpan.FromSeconds(20), service.Position, "Stopped seek must persist pending position");
                    engine.Calls.Clear();
                    service.Play();
                    AssertEqual(AudioPlaybackState.Playing, service.State);
                    AssertEqual("Open,Seek:20.0,Play", string.Join(",", engine.Calls),
                        "Pending position must be applied after Open and before Play");
                    AssertEqual(2, engine.OpenCount, "Play after Stop must reopen the audio file");

                    engine.RaiseEnded();
                    AssertEqual(AudioPlaybackState.Stopped, service.State);
                    AssertTrue(engine.IsClosed, "Natural end must release the audio file");

                    service.Play();
                    AssertEqual(3, engine.OpenCount, "Play after natural end must reopen the audio file");
                    engine.RaiseFailed("decoder error");
                    AssertEqual(AudioPlaybackState.Stopped, service.State);
                    AssertEqual("decoder error", lastFailure);

                    service.SetSource(Path.Combine(tempDir, "missing.wav"));
                    service.Play();
                    AssertEqual(AudioPlaybackState.Stopped, service.State);
                    AssertTrue(!string.IsNullOrWhiteSpace(lastFailure), "Missing audio file must report playback failure");

                    // Engine open / play failures must surface via PlaybackFailed instead of escaping Play()
                    engine.OpenException = new InvalidOperationException("decoder missing");
                    service.SetSource(audioFile);
                    service.Play();
                    AssertEqual(AudioPlaybackState.Stopped, service.State);
                    AssertTrue(lastFailure is not null && lastFailure.Contains("decoder missing", StringComparison.Ordinal),
                        "Open failure must be reported through PlaybackFailed: " + lastFailure);
                    engine.OpenException = null;

                    engine.PlayException = new InvalidOperationException("play failure");
                    service.Play();
                    AssertEqual(AudioPlaybackState.Stopped, service.State);
                    AssertTrue(lastFailure is not null && lastFailure.Contains("play failure", StringComparison.Ordinal),
                        "Play failure must be reported through PlaybackFailed: " + lastFailure);
                    engine.PlayException = null;

                    var previousCloses = engine.CloseCount;
                    service.SetSource(audioFile);
                    service.Play();
                    service.SetSource(Path.Combine(tempDir, "next.wav"));
                    AssertEqual(AudioPlaybackState.Stopped, service.State);
                    AssertEqual(previousCloses + 1, engine.CloseCount, "Switching attached audio must stop and close previous playback");
                }

                // B. MainWindow attached-audio bar exposes play/pause/stop controls and reflects live state
                await RunOnStaThread(() =>
                {
                    var settingsDir = Path.Combine(tempDir, "ui-playback");
                    Directory.CreateDirectory(settingsDir);
                    var settingsSvc = new SettingsService(settingsDir);
                    using var histSvc = new HistoryService(settingsDir);
                    using var recSvc = new RecordingHistoryService(settingsDir);
                    recSvc.Load();
                    var uiEngine = new FakeAudioPlaybackEngine { Duration = TimeSpan.FromSeconds(58) };
                    using var playback = new AudioPlaybackService(uiEngine);
                    var settings = new AppSettings
                    {
                        BaseUrl = "https://api.openai.com/v1",
                        ApiKey = "key",
                        Model = "gpt-4o-mini",
                        SttProvider = SttProvider.Mistral,
                        SttBaseUrl = AppSettings.MistralBaseUrl,
                        SttApiKey = "stt-key",
                        SttModel = AppSettings.DefaultMistralSttModel,
                        HistoryRetentionDays = 30,
                        UiLanguage = "en-US"
                    };
                    var actions = TextAction.CreateDefaults("en-US");
                    using var ai = new OpenAiCompatibleClient();
                    var updSvc = new UpdateService();
                    var win = new MainWindow(settingsSvc, histSvc, ai, updSvc, settings, actions, recSvc, playback);

                    var audioBar = (Border)win.FindName("AudioAttachmentBorder");
                    var playBtn = (Button)win.FindName("PlayPauseAudioButton");
                    var stopBtn = (Button)win.FindName("StopAudioPlaybackButton");
                    var playLabel = (TextBlock)win.FindName("PlayPauseAudioLabel");
                    var stopLabel = (TextBlock)win.FindName("StopAudioPlaybackLabel");
                    var slider = (Slider)win.FindName("AudioPlaybackSlider");
                    var timeText = (TextBlock)win.FindName("AudioPlaybackTimeText");

                    AssertTrue(MainWindow.CanControlAudioPlayback(isStoppingRecording: false, isRecordingActive: false),
                        "Playback must be controllable when idle");
                    AssertTrue(!MainWindow.CanControlAudioPlayback(isStoppingRecording: false, isRecordingActive: true),
                        "Playback must be blocked while meeting recording is active");
                    AssertTrue(!MainWindow.CanControlAudioPlayback(isStoppingRecording: true, isRecordingActive: false),
                        "Playback must be blocked while stopping recording");

                    win.SetAttachedAudio(new AudioAttachment(
                        audioFile,
                        "Playback Test.wav",
                        TimeSpan.FromSeconds(58),
                        new FileInfo(audioFile).Length,
                        1,
                        IsTemporaryRecording: false));
                    AssertEqual(Visibility.Visible, audioBar.Visibility, "Audio attachment bar must be visible");
                    AssertTrue(playBtn.IsEnabled, "Play button must be enabled for attached audio");
                    AssertTrue(!stopBtn.IsEnabled, "Stop button must be disabled before playback starts");
                    AssertTrue(slider.IsEnabled, "Seek slider must be enabled for attached audio");
                    AssertEqual(L.Get("Main.AudioPlay"), playLabel.Text);
                    AssertEqual(L.Get("Main.AudioStop"), stopLabel.Text);
                    AssertEqual("00:00 / 00:58", timeText.Text);
                    AssertEqual(0.0, slider.Value);

                    var playHandler = typeof(MainWindow).GetMethod("PlayPauseAudioButton_Click", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var stopHandler = typeof(MainWindow).GetMethod("StopAudioPlaybackButton_Click", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var refreshHandler = typeof(MainWindow).GetMethod("RefreshAudioPlaybackUi", BindingFlags.NonPublic | BindingFlags.Instance)!;

                    // Seeking while stopped stores pending position; Play starts from that position
                    slider.Value = 500; // 50% of 58s = 29s
                    AssertEqual(AudioPlaybackState.Stopped, playback.State);
                    AssertEqual(TimeSpan.FromSeconds(29), playback.Position);
                    AssertEqual("00:29 / 00:58", timeText.Text);

                    uiEngine.Calls.Clear();
                    playHandler.Invoke(win, [playBtn, new RoutedEventArgs()]);
                    AssertEqual("Open,Seek:29.0,Play", string.Join(",", uiEngine.Calls),
                        "Dragging the progress slider before Play must start playback from the chosen position");
                    AssertEqual(AudioPlaybackState.Playing, playback.State);
                    AssertEqual(L.Get("Main.AudioPause"), playLabel.Text);
                    AssertTrue(stopBtn.IsEnabled, "Stop button must be enabled while playing");

                    // Seek while playing updates playback position immediately
                    slider.Value = 750; // 75% of 58s = 43.5s
                    AssertEqual(TimeSpan.FromMilliseconds(43500), uiEngine.LastSeekPosition);
                    AssertEqual("00:43 / 00:58", timeText.Text);
                    AssertTrue(Math.Abs(slider.Value - 750.0) < 0.01, $"Seek slider value should remain 750, got {slider.Value}");

                    uiEngine.Position = TimeSpan.FromSeconds(29);
                    refreshHandler.Invoke(win, null);
                    AssertEqual("00:29 / 00:58", timeText.Text);
                    AssertTrue(Math.Abs(slider.Value - 500.0) < 0.01, $"Progress should track ~50% (500), got {slider.Value}");

                    // Dragging must not Seek on every mouse move; only commit one Seek on release
                    var draggingField = typeof(MainWindow).GetField("_isDraggingPlaybackSlider", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var commitDragMethod = typeof(MainWindow).GetMethod("CommitAudioPlaybackSliderDrag", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var seekCountBeforeDrag = uiEngine.SeekCount;
                    draggingField.SetValue(win, true);
                    slider.Value = 100;
                    slider.Value = 200; // 20% of 58s = 11.6s
                    AssertEqual(seekCountBeforeDrag, uiEngine.SeekCount,
                        "Dragging the slider must not call Seek for every intermediate value");
                    refreshHandler.Invoke(win, null);
                    AssertTrue(Math.Abs(slider.Value - 200.0) < 0.01,
                        "Timer refresh must not overwrite the dragged slider position");
                    AssertEqual("00:11 / 00:58", timeText.Text);
                    commitDragMethod.Invoke(win, null);
                    AssertEqual(seekCountBeforeDrag + 1, uiEngine.SeekCount,
                        "Releasing the drag must commit exactly one Seek");
                    AssertEqual(TimeSpan.FromMilliseconds(11600), uiEngine.LastSeekPosition);
                    AssertEqual(AudioPlaybackState.Playing, playback.State);

                    playHandler.Invoke(win, [playBtn, new RoutedEventArgs()]);
                    AssertEqual(AudioPlaybackState.Paused, playback.State);
                    AssertEqual(L.Get("Main.AudioPlay"), playLabel.Text);
                    AssertTrue(stopBtn.IsEnabled, "Stop button must remain enabled while paused");

                    playHandler.Invoke(win, [playBtn, new RoutedEventArgs()]);
                    AssertEqual(AudioPlaybackState.Playing, playback.State);
                    AssertEqual(1, uiEngine.OpenCount, "Resuming from pause must not reopen the audio file");

                    stopHandler.Invoke(win, [stopBtn, new RoutedEventArgs()]);
                    AssertEqual(AudioPlaybackState.Stopped, playback.State);
                    AssertEqual(L.Get("Main.AudioPlay"), playLabel.Text);
                    AssertTrue(!stopBtn.IsEnabled, "Stop button must disable after stopping");
                    AssertEqual("00:00 / 00:58", timeText.Text);
                    AssertEqual(0.0, slider.Value);

                    win.ClearAttachedAudio();
                    AssertEqual(Visibility.Collapsed, audioBar.Visibility, "Clearing audio must hide the attachment bar");
                    AssertTrue(!playback.HasSource, "Clearing audio must clear playback source");
                    AssertTrue(!playBtn.IsEnabled, "Play button must be disabled without attached audio");
                    AssertTrue(!slider.IsEnabled, "Seek slider must be disabled without attached audio");

                    win.PrepareForExit();
                    win.Close();
                });
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        });

        // 33. Portable Data Directory Resolution & Automatic Legacy Data Migration
        await RunTest("Portable Data Directory Resolution & Legacy Migration", () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "TrayTextPortable_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tempRoot);
            try
            {
                var exeDir = Path.Combine(tempRoot, "portable");
                var legacyDir = Path.Combine(tempRoot, "legacy");
                Directory.CreateDirectory(exeDir);
                Directory.CreateDirectory(Path.Combine(legacyDir, "recordings"));
                File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"Model\":\"legacy\"}");
                File.WriteAllText(Path.Combine(legacyDir, "actions.json"), "[]");
                File.WriteAllText(Path.Combine(legacyDir, "recordings", "a.m4a"), "AUDIO");
                var exePath = Path.Combine(exeDir, "TrayText.exe");

                var resolved = AppDataDirectory.ResolveForExecutable(exePath, legacyDir);
                AssertEqual(Path.Combine(exeDir, AppDataDirectory.FolderName), resolved,
                    "Portable Data subfolder next to the EXE should be preferred");
                AssertEqual("{\"Model\":\"legacy\"}",
                    File.ReadAllText(Path.Combine(resolved, "settings.json")),
                    "Legacy settings must migrate into the portable Data directory");
                AssertEqual("[]", File.ReadAllText(Path.Combine(resolved, "actions.json")),
                    "Legacy actions must migrate into the portable Data directory");
                AssertEqual("AUDIO",
                    File.ReadAllText(Path.Combine(resolved, "recordings", "a.m4a")),
                    "Legacy recordings must migrate into Data\\recordings");
                AssertTrue(!File.Exists(Path.Combine(legacyDir, "settings.json")),
                    "Legacy settings must no longer be present at the active legacy path after migration");
                AssertTrue(!Directory.Exists(legacyDir),
                    "Legacy directory should be renamed to a backup after a successful migration");
                var backups = Directory.GetDirectories(tempRoot, "legacy.migrated-backup*");
                AssertEqual(1, backups.Length,
                    "Old data directory must be retained as .migrated-backup for recovery");
                AssertEqual("{\"Model\":\"legacy\"}",
                    File.ReadAllText(Path.Combine(backups[0], "settings.json")),
                    "Backup directory must preserve the legacy settings");
                AssertEqual("AUDIO",
                    File.ReadAllText(Path.Combine(backups[0], "recordings", "a.m4a")),
                    "Backup directory must preserve the legacy recordings");

                // Existing portable data must never be overwritten by stale legacy files
                File.WriteAllText(Path.Combine(resolved, "settings.json"), "{\"Model\":\"portable\"}");
                Directory.CreateDirectory(legacyDir);
                File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"Model\":\"stale-legacy\"}");
                var again = AppDataDirectory.ResolveForExecutable(exePath, legacyDir);
                AssertEqual(resolved, again);
                AssertEqual("{\"Model\":\"portable\"}",
                    File.ReadAllText(Path.Combine(again, "settings.json")),
                    "Existing portable Data must not be overwritten by legacy migration");

                // Unwritable program directory falls back to the legacy LocalAppData directory
                var blockedExeDir = Path.Combine(tempRoot, "blocked");
                Directory.CreateDirectory(blockedExeDir);
                File.WriteAllText(Path.Combine(blockedExeDir, AppDataDirectory.FolderName), "blocker file");
                var fallback = AppDataDirectory.ResolveForExecutable(
                    Path.Combine(blockedExeDir, "TrayText.exe"),
                    legacyDir);
                AssertEqual(legacyDir, fallback,
                    "Unwritable program directory must fall back to LocalAppData");

                // A failure midway through copying must remove the staging directory and leave legacy data untouched
                var failExeDir = Path.Combine(tempRoot, "migrate-fail-exe");
                var failLegacyDir = Path.Combine(tempRoot, "migrate-fail-legacy");
                Directory.CreateDirectory(failExeDir);
                Directory.CreateDirectory(Path.Combine(failLegacyDir, "recordings"));
                File.WriteAllText(Path.Combine(failLegacyDir, "settings.json"), "{\"Model\":\"legacy-fail\"}");
                var lockedAudio = Path.Combine(failLegacyDir, "recordings", "locked.m4a");
                File.WriteAllText(lockedAudio, "LOCKED");
                using (var lockStream = new FileStream(lockedAudio, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var failedResolved = AppDataDirectory.ResolveForExecutable(
                        Path.Combine(failExeDir, "TrayText.exe"),
                        failLegacyDir);
                    AssertEqual(failLegacyDir, failedResolved,
                        "Failed migration must fall back to the legacy directory");
                    AssertTrue(!Directory.Exists(Path.Combine(failExeDir, AppDataDirectory.FolderName)),
                        "Failed migration must not leave a partial Data directory");
                    AssertEqual(0, Directory.GetFileSystemEntries(failExeDir).Length,
                        "Failed migration must clean up the temporary staging directory");
                    AssertTrue(File.Exists(Path.Combine(failLegacyDir, "settings.json")),
                        "Failed migration must preserve legacy data");
                }
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }

            return Task.CompletedTask;
        });

        // Legacy Removed STT Enum Fallback (Magpie / HexLocal in old settings.json must never corrupt or overwrite Deepgram config)
        await RunTest("Legacy Removed STT Enum Values Gracefully Fall Back Without Corrupting Settings", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"TrayText-legacy-enum-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var svc = new SettingsService(tempDir);
                var encDeepgramKey = CredentialProtector.Protect("dg-real-secret-key");
                var encMagpieKey = CredentialProtector.Protect("magpie-stale-key");

                // 1) Existing saved Deepgram config must be preserved and hydrated (never overwritten by Magpie/HexLocal)
                foreach (var removedProvider in new[] { "HexLocal", "Magpie", "999", "-1", "UnknownFutureProvider" })
                {
                    File.WriteAllText(
                        svc.SettingsFilePath,
                        $$"""
                        {
                          "BaseUrl": "https://api.openai.com/v1",
                          "Model": "gpt-4o",
                          "SttProvider": "{{removedProvider}}",
                          "SttBaseUrl": "https://magpie.example/v1",
                          "EncryptedSttApiKey": "{{encMagpieKey}}",
                          "SttModel": "mistral/voxtral-mini-transcribe-3",
                          "SttProviderConfigs": {
                            "Deepgram": {
                              "BaseUrl": "https://api.deepgram.com/v1",
                              "EncryptedApiKey": "{{encDeepgramKey}}",
                              "Model": "nova-3",
                              "CachedModels": ["nova-3", "nova-2"]
                            }
                          },
                          "OcrProvider": "UnknownOldOcr",
                          "OcrBaseUrl": "https://old-ocr.example/v1",
                          "OcrModel": "old-model"
                        }
                        """);
                    var loaded = svc.LoadSettings();
                    AssertTrue(string.IsNullOrWhiteSpace(svc.LastLoadWarning),
                        $"Removed provider '{removedProvider}' must not trigger corrupt-settings fallback: {svc.LastLoadWarning}");
                    AssertEqual("gpt-4o", loaded.Model, "Existing user model must be preserved");
                    AssertEqual(SttProvider.Deepgram, loaded.SttProvider, $"Removed SttProvider '{removedProvider}' should fall back to Deepgram");
                    AssertEqual(AppSettings.DeepgramBaseUrl, loaded.SttBaseUrl, "Fallback must hydrate Deepgram BaseUrl instead of leaking Magpie URL");
                    AssertEqual("dg-real-secret-key", loaded.SttApiKey, "Fallback must hydrate saved Deepgram API key");
                    AssertEqual("nova-3", loaded.SttModel, "Fallback must hydrate saved Deepgram model");
                    AssertEqual(OcrProvider.SameAsCurrent, loaded.OcrProvider, "Unknown OcrProvider should fall back to SameAsCurrent");
                    AssertEqual(string.Empty, loaded.OcrBaseUrl, "Fallback to SameAsCurrent must clear stale OcrBaseUrl");

                    // Saving immediately afterwards must NOT overwrite saved Deepgram config
                    svc.SaveSettings(loaded);
                    var reloaded = svc.LoadSettings();
                    AssertEqual("dg-real-secret-key", reloaded.GetSttProviderConfig(SttProvider.Deepgram).ApiKey,
                        "SaveSettings after fallback must preserve saved Deepgram key");
                }

                // 2) Without existing Deepgram entry, fallback must reset top-level to clean Deepgram defaults (no Hex path leak)
                // Also verify composite JSON tokens ({}, []), null, and out-of-range ints don't crash reader
                File.WriteAllText(
                    svc.SettingsFilePath,
                    """
                    {
                      "BaseUrl": "https://api.openai.com/v1",
                      "Model": "gpt-4o",
                      "SttProvider": {"bad": [1, 2]},
                      "SttBaseUrl": "C:\\Tools\\hex.com",
                      "SttModel": "nemotron_3_5_asr",
                      "OcrProvider": [99]
                    }
                    """);
                var compositeLoaded = svc.LoadSettings();
                AssertTrue(string.IsNullOrWhiteSpace(svc.LastLoadWarning), "Composite enum tokens must be skipped cleanly");
                AssertEqual(SttProvider.Deepgram, compositeLoaded.SttProvider);
                AssertEqual(AppSettings.DeepgramBaseUrl, compositeLoaded.SttBaseUrl, "Clean Deepgram default URL must replace stale Hex CLI path");
                AssertEqual(AppSettings.DefaultDeepgramSttModel, compositeLoaded.SttModel);
                AssertEqual(OcrProvider.SameAsCurrent, compositeLoaded.OcrProvider);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }

            return Task.CompletedTask;
        });

        // RapidOCR Local Engine: Executable Discovery, Model Presets, Reading-Order Box Merge & Mocked OCR E2E
        await RunTest("RapidOcrLocalService Discovery, Layout Merge & Mocked StreamImageOcrAsync", async () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"TrayText-rapidocr-test-{Guid.NewGuid():N}");
            var nestedDir = Path.Combine(tempRoot, "ocr", "RapidOCR-json_v0.2.0");
            var modelsDir = Path.Combine(nestedDir, "models");
            Directory.CreateDirectory(modelsDir);
            try
            {
                var fakeExe = Path.Combine(nestedDir, "RapidOCR-json.exe");
                File.WriteAllText(fakeExe, "stub");
                File.WriteAllText(Path.Combine(modelsDir, "ch_PP-OCRv4_det_infer.onnx"), "stub");
                File.WriteAllText(Path.Combine(modelsDir, "ch_ppocr_mobile_v2.0_cls_infer.onnx"), "stub");
                File.WriteAllText(Path.Combine(modelsDir, "ch_PP-OCRv4_rec_infer.onnx"), "stub");
                File.WriteAllText(Path.Combine(modelsDir, "ppocr_keys_v1.txt"), "stub");
                File.WriteAllText(Path.Combine(modelsDir, "ch_PP-OCRv3_det_infer.onnx"), "stub");
                File.WriteAllText(Path.Combine(modelsDir, "en_PP-OCRv3_rec_infer.onnx"), "stub");
                File.WriteAllText(Path.Combine(modelsDir, "en_dict.txt"), "stub");

                // 1) Auto-discovery in nested Data\ocr\RapidOCR-json_v0.2.0\
                var autoFound = RapidOcrLocalService.TryFindExecutable(string.Empty, appDataDir: tempRoot);
                AssertEqual(Path.GetFullPath(fakeExe), autoFound, "Auto-discovery should locate nested RapidOCR-json.exe");
                AssertEqual(Path.GetFullPath(fakeExe), RapidOcrLocalService.TryFindExecutable(nestedDir), "Directory path should resolve to exe");

                // 2) Preset discovery & startup args
                var presets = RapidOcrLocalService.DiscoverAvailableModelPresets(fakeExe);
                AssertEqual(2, presets.Count, "Should detect ppocr-v4-zh and ppocr-v3-en");
                AssertEqual("ppocr-v4-zh", presets[0]);
                AssertEqual("ppocr-v3-en", presets[1]);

                var v4Args = RapidOcrLocalService.BuildStartupArguments(fakeExe, "ppocr-v4-zh");
                AssertTrue(v4Args.Contains("--ensureAscii=1"), "Must force ASCII JSON output");
                AssertTrue(v4Args.Contains("--det=ch_PP-OCRv4_det_infer.onnx"), "v4 preset must pass v4 det model");
                AssertTrue(v4Args.Contains("--rec=ch_PP-OCRv4_rec_infer.onnx"), "v4 preset must pass v4 rec model");

                // 3) Reading-order box reconstruction (out-of-order boxes across 2 lines, CJK punctuation + Latin spacing)
                const string mockOcrJson = """
                {
                  "code": 100,
                  "data": [
                    { "box": [[10, 50], [180, 50], [180, 72], [10, 72]], "score": 0.98, "text": "Second line" },
                    { "box": [[95, 10], [190, 10], [190, 32], [95, 32]], "score": 0.99, "text": "世界" },
                    { "box": [[10, 11], [90, 11], [90, 33], [10, 33]], "score": 0.99, "text": "你好，" },
                    { "box": [[210, 10], [280, 10], [280, 32], [210, 32]], "score": 0.97, "text": "TrayText" }
                  ]
                }
                """;
                var formatted = RapidOcrLocalService.ParseAndFormatOcrResponse(mockOcrJson, isEnglish: false);
                var expectedFormatted = $"你好，世界 TrayText{Environment.NewLine}Second line";
                AssertEqual(expectedFormatted, formatted, "OCR boxes must sort into reading order with natural CJK/punctuation/Latin spacing");

                // code 101 -> empty string
                AssertEqual(string.Empty,
                    RapidOcrLocalService.ParseAndFormatOcrResponse("""{"code":101,"data":"No text found in image."}""", isEnglish: true));

                // code 200 -> throws OpenAiClientException
                var threwOn200 = false;
                try { _ = RapidOcrLocalService.ParseAndFormatOcrResponse("""{"code":200,"data":"Image path does not exist."}""", isEnglish: true); }
                catch (OpenAiClientException ex) { threwOn200 = ex.Message.Contains("200", StringComparison.Ordinal); }
                AssertTrue(threwOn200, "Error code 200 must throw OpenAiClientException");

                // Malformed JSON types must throw OpenAiClientException (never InvalidOperationException) or skip bad entries
                var threwOnStringCode = false;
                try { _ = RapidOcrLocalService.ParseAndFormatOcrResponse("""{"code":"100","data":[]}""", isEnglish: true); }
                catch (OpenAiClientException) { threwOnStringCode = true; }
                AssertTrue(threwOnStringCode, "Non-integer code must throw OpenAiClientException");
                AssertEqual("ok",
                    RapidOcrLocalService.ParseAndFormatOcrResponse(
                        """{"code":100,"data":[{"text":123,"box":[[0,0],[10,0],[10,10],[0,10]]},{"text":"ok","box":[[0,20],[20,20],[20,30],[0,30]]}]}""",
                        isEnglish: true),
                    "Non-string text entry must be skipped safely");

                // 3b) DownloadAndInstallEngineAsync SHA256 mismatch & HTTP 404 cleanup against local HttpListener
                var dlPort = GetFreePort();
                using (var dlServer = new HttpListener())
                {
                    dlServer.Prefixes.Add($"http://127.0.0.1:{dlPort}/");
                    dlServer.Start();
                    using var dlCts = new CancellationTokenSource();
                    var dlTask = Task.Run(async () =>
                    {
                        while (!dlCts.IsCancellationRequested)
                        {
                            HttpListenerContext ctx;
                            try { ctx = await dlServer.GetContextAsync(); }
                            catch { break; }
                            if (ctx.Request.Url!.AbsolutePath.EndsWith("/bad-sha.7z", StringComparison.Ordinal))
                            {
                                var payload = Encoding.UTF8.GetBytes("not-matching-sha");
                                ctx.Response.ContentLength64 = payload.Length;
                                await ctx.Response.OutputStream.WriteAsync(payload);
                            }
                            else
                            {
                                ctx.Response.StatusCode = 404;
                            }
                            ctx.Response.Close();
                        }
                    });

                    try
                    {
                        using var dlSvc = new RapidOcrLocalService();
                        var dlSettings = new AppSettings { ProxyMode = ProxyMode.Direct, UiLanguage = "en-US" };
                        var dlDataDir = Path.Combine(tempRoot, "dl-verify");

                        var shaFailed = false;
                        try
                        {
                            await dlSvc.DownloadAndInstallEngineAsync(
                                dlSettings, null, CancellationToken.None,
                                appDataDir: dlDataDir,
                                downloadUrlOverride: $"http://127.0.0.1:{dlPort}/bad-sha.7z",
                                expectedSha256Override: new string('0', 64));
                        }
                        catch (OpenAiClientException ex)
                        {
                            shaFailed = ex.Message.Contains("SHA256", StringComparison.OrdinalIgnoreCase);
                        }
                        AssertTrue(shaFailed, "SHA256 mismatch must throw OpenAiClientException");
                        AssertEqual(0, Directory.GetFiles(Path.Combine(dlDataDir, "ocr"), "*.part").Length,
                            "Failed SHA256 download must clean up .part file");

                        var http404Failed = false;
                        try
                        {
                            await dlSvc.DownloadAndInstallEngineAsync(
                                dlSettings, null, CancellationToken.None,
                                appDataDir: dlDataDir,
                                downloadUrlOverride: $"http://127.0.0.1:{dlPort}/missing.7z",
                                expectedSha256Override: string.Empty);
                        }
                        catch (OpenAiClientException ex)
                        {
                            http404Failed = ex.Message.Contains("404", StringComparison.Ordinal);
                        }
                        AssertTrue(http404Failed, "HTTP 404 download must throw OpenAiClientException");
                    }
                    finally
                    {
                        dlCts.Cancel();
                        dlServer.Stop();
                        try { await dlTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                    }
                }

                // 3c) Real child process daemon lifecycle: startup, reuse, idle auto-shutdown & concurrent Dispose safety
                var stubCmd = Path.Combine(tempRoot, "rapid-stub.cmd");
                File.WriteAllText(stubCmd,
                    "@echo off\r\n" +
                    "echo OCR init completed.\r\n" +
                    ":loop\r\n" +
                    "set /p line=\r\n" +
                    "if errorlevel 1 exit /b 0\r\n" +
                    "echo {\"code\":100,\"data\":[{\"box\":[[0,0],[40,0],[40,16],[0,16]],\"score\":0.99,\"text\":\"stub-ok\"}]}\r\n" +
                    "goto loop\r\n");
                var stubImg = new ImageInput(new byte[] { 1, 2, 3, 4 }, "image/png", "s.png", 10, 10);
                using (var realSvc = new RapidOcrLocalService(idleTimeout: TimeSpan.FromMilliseconds(200)))
                {
                    var r1 = await realSvc.RecognizeImageAsync(stubCmd, null, stubImg, TimeSpan.FromSeconds(10), isEnglish: true, CancellationToken.None);
                    var r2 = await realSvc.RecognizeImageAsync(stubCmd, null, stubImg, TimeSpan.FromSeconds(10), isEnglish: true, CancellationToken.None);
                    AssertEqual("stub-ok", r1, "First real daemon call should succeed");
                    AssertEqual("stub-ok", r2, "Second reused daemon call should succeed");
                    // Let idle timer fire and dispose concurrently — must not throw ObjectDisposedException
                    await Task.Delay(350);
                    realSvc.Dispose();
                }

                // 4) End-to-end OpenAiCompatibleClient.StreamImageOcrAsync & TestOcrConnectionAndListModelsAsync with invalid proxy
                string? capturedRequest = null;
                IReadOnlyList<string>? capturedArgs = null;
                var returnEmpty = false;
                using var mockRapid = new RapidOcrLocalService((exe, args, reqLine, _, _) =>
                {
                    AssertEqual(Path.GetFullPath(fakeExe), exe);
                    capturedArgs = args;
                    capturedRequest = reqLine;
                    return Task.FromResult(returnEmpty
                        ? """{"code":101,"data":"No text found in image."}"""
                        : mockOcrJson);
                });
                using var ai = new OpenAiCompatibleClient(mockRapid);
                var settings = new AppSettings
                {
                    OcrProvider = OcrProvider.RapidOcrLocal,
                    OcrBaseUrl = fakeExe,
                    OcrModel = "ppocr-v4-zh",
                    UiLanguage = "zh-CN",
                    // Deliberately invalid proxy to confirm RapidOcrLocal never touches HTTP/proxy stack
                    ProxyMode = ProxyMode.Custom,
                    ProxyHost = "invalid proxy host ::::",
                    ProxyPort = 0
                };
                AssertTrue(!settings.NeedsOcrSetup(), "RapidOcrLocal must not require BaseUrl/ApiKey setup prompt");

                var testRes = await ai.TestOcrConnectionAndListModelsAsync(settings, CancellationToken.None);
                AssertTrue(testRes.Success, $"RapidOcrLocal connection test should succeed: {testRes.Message}");
                AssertEqual(2, testRes.Models.Count);
                AssertEqual("ppocr-v4-zh", testRes.Models[0]);

                var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
                var img = new ImageInput(pngBytes, "image/png", "sample.png", 100, 50);
                var output = new StringBuilder();
                await ai.StreamImageOcrAsync(settings, img, null, c => output.Append(c.AnswerDelta), CancellationToken.None);
                AssertEqual(expectedFormatted, output.ToString());
                AssertTrue(capturedRequest is not null && capturedRequest.Contains(Convert.ToBase64String(pngBytes), StringComparison.Ordinal),
                    "RapidOCR request must send raw base64 image payload");
                AssertTrue(capturedArgs is not null && capturedArgs.Contains("--rec=ch_PP-OCRv4_rec_infer.onnx"),
                    "RapidOCR args should pass selected v4 rec model");

                // Empty image (code 101) throws clear no-text exception
                returnEmpty = true;
                var threwNoText = false;
                try
                {
                    await ai.StreamImageOcrAsync(settings, img, null, _ => { }, CancellationToken.None);
                }
                catch (OpenAiClientException ex)
                {
                    threwNoText = ex.Message.Contains("未在图片中识别到文字", StringComparison.Ordinal);
                }
                AssertTrue(threwNoText, "Blank image (code 101) should surface clear no-text message");
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        });

        // SettingsWindow UI: RapidOcrLocal hides API Key, shows Download button, and STT list excludes Magpie & HexLocal
        await RunTest("SettingsWindow RapidOcrLocal OCR UI Toggle & Clean STT Provider List", async () =>
        {
            await RunOnStaThread(() =>
            {
                    var settings = new AppSettings
                    {
                        UiLanguage = "zh-CN",
                        OcrProvider = OcrProvider.RapidOcrLocal,
                        OcrBaseUrl = string.Empty,
                        OcrModel = AppSettings.DefaultRapidOcrModel,
                        OcrCachedModels = ["ppocr-v4-zh", "ppocr-v3-en"]
                    };
                var tempDir = Path.Combine(Path.GetTempPath(), $"TrayText-rapidocr-ui-{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempDir);
                using var ai = new OpenAiCompatibleClient();
                var win = new SettingsWindow(
                    settings,
                    TextAction.CreateDefaults("zh-CN"),
                    ai,
                    new UpdateService(),
                    new HistoryService(tempDir),
                    "1.0.24");
                try
                {
                    var ocrCombo = (ComboBox)win.FindName("OcrProviderComboBox")!;
                    var ocrDetail = (FrameworkElement)win.FindName("OcrDetailGrid")!;
                    var ocrBaseLabel = (TextBlock)win.FindName("OcrBaseUrlLabel")!;
                    var ocrKeyLabel = (TextBlock)win.FindName("OcrApiKeyLabel")!;
                    var ocrKeyPanel = (FrameworkElement)win.FindName("OcrApiKeyPanel")!;
                    var ocrDownloadBtn = (Button)win.FindName("DownloadOcrEngineButton")!;
                    var ocrModelCombo = (ComboBox)win.FindName("OcrModelComboBox")!;
                    var sttCombo = (ComboBox)win.FindName("SttProviderComboBox")!;

                    AssertEqual(3, ocrCombo.SelectedIndex, "RapidOcrLocal should select index 3");
                    AssertEqual(Visibility.Visible, ocrDetail.Visibility);
                    AssertEqual(Visibility.Collapsed, ocrKeyLabel.Visibility, "API Key label must be hidden for RapidOcrLocal");
                    AssertEqual(Visibility.Collapsed, ocrKeyPanel.Visibility, "API Key panel must be hidden for RapidOcrLocal");
                    AssertEqual(Visibility.Visible, ocrDownloadBtn.Visibility, "Download Engine button must be visible for RapidOcrLocal");
                    AssertEqual(2, ocrModelCombo.Items.Count, "Discovered RapidOCR presets should not be padded with uninstalled presets");
                    AssertTrue(ocrBaseLabel.Text.Contains("RapidOCR", StringComparison.OrdinalIgnoreCase),
                        $"Expected RapidOCR path label, got '{ocrBaseLabel.Text}'");

                    // Switch UI language while RapidOcrLocal is active -> labels stay localized as RapidOCR path
                    var langCombo = (ComboBox)win.FindName("LanguageComboBox")!;
                    langCombo.SelectedIndex = 1; // en-US
                    AssertEqual("RapidOCR Path", ocrBaseLabel.Text, "English language switch must keep RapidOCR Path label");
                    AssertEqual("Download Engine", ocrDownloadBtn.Content?.ToString(), "Download button must localize to English");
                    langCombo.SelectedIndex = 0; // restore zh-CN

                    // Switch to Mistral OCR -> API key controls reappear and Download button hides
                    ocrCombo.SelectedIndex = 1;
                    AssertEqual(Visibility.Visible, ocrKeyLabel.Visibility);
                    AssertEqual(Visibility.Visible, ocrKeyPanel.Visibility);
                    AssertEqual(Visibility.Collapsed, ocrDownloadBtn.Visibility);

                    // Confirm STT dropdown only contains the 5 supported providers (no Magpie, no HexLocal)
                    AssertEqual(5, sttCombo.Items.Count, "STT provider dropdown should contain exactly 5 items");
                }
                finally
                {
                    win.Close();
                    if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                }
            });
        });

        // MainWindow Default Width & History Drawer Dock/Overlay Threshold
        await RunTest("MainWindow Default Width Keeps Workspace Spacious With History Drawer Open", async () =>
        {
            await RunOnStaThread(() =>
            {
                var tempDir = Path.Combine(Path.GetTempPath(), $"TrayText-width-ui-{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempDir);
                var settingsSvc = new SettingsService(tempDir);
                var settings = new AppSettings
                {
                    BaseUrl = "https://api.openai.com/v1",
                    ApiKey = "sk-test",
                    Model = "gpt-4o",
                    HasCompletedInitialSetup = true,
                    UiLanguage = "zh-CN"
                };
                settingsSvc.SaveSettings(settings);
                var win = new MainWindow(
                    settingsSvc,
                    new HistoryService(tempDir),
                    new OpenAiCompatibleClient(),
                    new UpdateService(),
                    settings,
                    TextAction.CreateDefaults("zh-CN"),
                    new RecordingHistoryService(tempDir));
                try
                {
                    AssertTrue(win.Width >= 1040, $"Default MainWindow width should be >= 1040, got {win.Width}");
                    var mainRoot = (UIElement)win.Content;
                    var workspaceGrid = (Grid)win.FindName("MainWorkspaceGrid")!;
                    var historyColumn = (ColumnDefinition)win.FindName("HistoryColumn")!;
                    var historyDrawer = (Border)win.FindName("HistoryDrawerBorder")!;
                    var historyScrim = (Border)win.FindName("HistoryOverlayScrim")!;
                    var setOpenMethod = typeof(MainWindow).GetMethod("SetHistoryDrawerOpen", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var locChangedMethod = typeof(MainWindow).GetMethod("Window_LocationChanged", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var scrimClickMethod = typeof(MainWindow).GetMethod("HistoryOverlayScrim_MouseLeftButtonDown", BindingFlags.NonPublic | BindingFlags.Instance)!;

                    // 1) At default width (1040), opening history drawer docks side-by-side without scrim and leaves >= 700px
                    win.WorkAreaProviderOverride = () => new Rect(0, 0, 1920, 1080);
                    mainRoot.Measure(new Size(win.Width, win.Height));
                    mainRoot.Arrange(new Rect(0, 0, win.Width, win.Height));
                    mainRoot.UpdateLayout();

                    setOpenMethod.Invoke(win, [true]);
                    AssertEqual(MainWindow.HistoryDrawerDockedWidth, historyColumn.Width.Value,
                        "Default width should dock history drawer side-by-side");
                    AssertEqual(1, Grid.GetColumn(historyDrawer), "Docked history drawer must live in column 1");
                    AssertEqual(Visibility.Collapsed, historyScrim.Visibility, "Docked mode must keep overlay scrim hidden");
                    AssertEqual(KeyboardNavigationMode.Continue, KeyboardNavigation.GetTabNavigation(historyDrawer),
                        "Docked drawer should keep normal Tab navigation");
                    var remainingWorkspace = win.Width - historyColumn.Width.Value;
                    AssertTrue(remainingWorkspace >= 700,
                        $"Main workspace must retain >= 700px with history drawer docked, got {remainingWorkspace:F0}px");

                    // 2) Manually shrinking below dock threshold while drawer is open switches to overlay WITH dim scrim + Tab isolation + live theme sync
                    win.Width = 820;
                    var updateLayoutMethod = typeof(MainWindow).GetMethod("UpdateHistoryDrawerLayout", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    updateLayoutMethod.Invoke(win, [null]);
                    AssertEqual(0d, historyColumn.Width.Value,
                        "Narrower window below dock threshold must overlay history drawer instead of shrinking workspace");
                    AssertEqual(0, Grid.GetColumn(historyDrawer), "Overlay history drawer must sit in column 0");
                    AssertEqual(Visibility.Visible, historyScrim.Visibility, "Overlay mode must display dim backdrop scrim");
                    AssertEqual(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetTabNavigation(historyDrawer),
                        "Overlay drawer must cycle Tab navigation inside drawer");
                    AssertEqual(KeyboardNavigationMode.None, KeyboardNavigation.GetTabNavigation(workspaceGrid),
                        "Overlay mode must isolate main workspace from Tab focus behind scrim");

                    ThemeService.ApplyTheme(AppThemeMode.Dark);
                    AssertEqual((byte)0x66, ((SolidColorBrush)historyScrim.Background).Color.A,
                        "Switching to Dark theme must update HistoryOverlayScrim opacity live");
                    ThemeService.ApplyTheme(AppThemeMode.Light);
                    AssertEqual((byte)0x34, ((SolidColorBrush)historyScrim.Background).Color.A,
                        "Switching back to Light theme must update HistoryOverlayScrim opacity live");

                    // Clicking overlay scrim closes drawer & restores Tab navigation
                    var fakeScrimClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    {
                        RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                        Source = historyScrim
                    };
                    scrimClickMethod.Invoke(win, [historyScrim, fakeScrimClick]);
                    AssertEqual(Visibility.Collapsed, historyScrim.Visibility, "Clicking overlay scrim must close drawer and hide scrim");
                    AssertEqual(KeyboardNavigationMode.Continue, KeyboardNavigation.GetTabNavigation(workspaceGrid),
                        "Closing overlay drawer must restore main workspace Tab navigation");

                    // 3) Deterministic wide-monitor auto-expand, idempotent reopen, and non-teleporting Left after user moves window
                    win.Width = 600;
                    win.Left = 100;
                    setOpenMethod.Invoke(win, [true]);
                    AssertTrue(win.Width >= MainWindow.HistoryDrawerDockMinWidth,
                        $"Opening history on narrow 600px window should auto-expand to >= {MainWindow.HistoryDrawerDockMinWidth}, got {win.Width}");
                    AssertEqual(MainWindow.HistoryDrawerDockedWidth, historyColumn.Width.Value,
                        "Auto-expanded window must dock history drawer side-by-side with zero overlap");
                    AssertEqual(Visibility.Collapsed, historyScrim.Visibility, "Auto-expanded docked drawer must not show scrim");

                    // Calling SetHistoryDrawerOpen(true) again while already open must be idempotent and NOT lose saved restore width
                    setOpenMethod.Invoke(win, [true]);

                    // User drags window to Left=250 while open -> closing drawer restores Width=600 without teleporting Left back to 100!
                    win.Left = 250;
                    locChangedMethod.Invoke(win, [win, EventArgs.Empty]);
                    setOpenMethod.Invoke(win, [false]);
                    AssertEqual(600d, win.Width, "Closing history drawer should restore original narrow window width");
                    AssertEqual(250d, win.Left, "Closing history drawer must NOT teleport Left back after user moved the window");

                    // 4) Narrow-monitor fallback (WorkArea < 920 + 16) stays at current width and uses overlay scrim
                    win.WorkAreaProviderOverride = () => new Rect(0, 0, 800, 600);
                    win.Width = 600;
                    setOpenMethod.Invoke(win, [true]);
                    AssertEqual(600d, win.Width, "Narrow monitor must not auto-expand beyond screen fit");
                    AssertEqual(Visibility.Visible, historyScrim.Visibility, "Narrow monitor fallback must display overlay scrim");
                    setOpenMethod.Invoke(win, [false]);

                    // 5) Maximized window must not mutate Width when toggling history drawer
                    win.WorkAreaProviderOverride = () => new Rect(0, 0, 1920, 1080);
                    win.Width = 600;
                    win.WindowState = WindowState.Maximized;
                    setOpenMethod.Invoke(win, [true]);
                    AssertEqual(600d, win.Width, "Maximized window must not mutate Width on drawer open");
                    setOpenMethod.Invoke(win, [false]);
                    win.WindowState = WindowState.Normal;
                }
                finally
                {
                    win.Close();
                    if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                }
            });
        });

        // KeepAwakeService Isolated Thread, Monotonic Timer, Failure Rollback & Hardened Tray Icon Badge
        await RunTest("KeepAwakeService Win32 Flags, Timed Auto-Off & Subtle Tray Icon Badge", async () =>
        {
            await RunOnStaThread(() =>
            {
                var callerThreadId = Environment.CurrentManagedThreadId;
                var recorded = new List<(int ThreadId, KeepAwakeService.ExecutionState Flags)>();
                var wallNow = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
                var monoNow = TimeSpan.FromMinutes(100);
                var events = new List<KeepAwakeState>();
                var secondSubscriberCount = 0;

                using (var svc = new KeepAwakeService(
                    setExecutionState: flags =>
                    {
                        lock (recorded) { recorded.Add((Environment.CurrentManagedThreadId, flags)); }
                        return KeepAwakeService.ExecutionState.Continuous;
                    },
                    utcNow: () => wallNow,
                    monotonicNow: () => monoNow,
                    reassertInterval: TimeSpan.FromSeconds(10)))
                {
                    svc.StateChanged += (_, _) => throw new InvalidOperationException("Subscriber failure must be isolated");
                    svc.StateChanged += (_, s) => { events.Add(s); secondSubscriberCount++; };

                    AssertEqual(KeepAwakeMode.Off, svc.CurrentState.Mode);
                    AssertTrue(svc.CurrentState.KeepScreenOn, "KeepScreenOn should default to true");
                    AssertEqual(0, recorded.Count, "Initial Off state must not invoke SetThreadExecutionState");

                    // TurnOff while already Off is a pure no-op
                    svc.TurnOff();
                    AssertEqual(0, recorded.Count, "TurnOff when already Off must not call Win32");
                    AssertEqual(0, events.Count, "TurnOff when already Off must not raise StateChanged");

                    // Toggling KeepScreenOn while Off updates preference without spawning thread or calling Win32
                    svc.SetKeepScreenOn(false);
                    AssertEqual(0, recorded.Count, "Toggling KeepScreenOn while Off should not invoke Win32");
                    AssertEqual(1, events.Count, "Toggling KeepScreenOn updates preference state");

                    // Enable Indefinite -> executes on dedicated isolated thread (never caller UI thread)
                    svc.SetIndefinite();
                    AssertEqual(KeepAwakeMode.Indefinite, svc.CurrentState.Mode);
                    AssertTrue(recorded.Count >= 1, "SetIndefinite must call SetThreadExecutionState");
                    var workerTid = recorded[^1].ThreadId;
                    AssertTrue(workerTid != callerThreadId, "SetThreadExecutionState must run on isolated worker thread, not UI thread");
                    AssertEqual(
                        KeepAwakeService.ExecutionState.Continuous | KeepAwakeService.ExecutionState.SystemRequired,
                        recorded[^1].Flags,
                        "System-only awake must set ES_CONTINUOUS | ES_SYSTEM_REQUIRED");

                    // Enable KeepScreenOn while active -> runs on SAME isolated worker thread with DisplayRequired
                    svc.SetKeepScreenOn(true);
                    AssertEqual(workerTid, recorded[^1].ThreadId, "Flag updates must stay on the same isolated worker thread");
                    AssertEqual(
                        KeepAwakeService.ExecutionState.Continuous |
                        KeepAwakeService.ExecutionState.SystemRequired |
                        KeepAwakeService.ExecutionState.DisplayRequired,
                        recorded[^1].Flags,
                        "Enabling KeepScreenOn while active must add ES_DISPLAY_REQUIRED");

                    // Timed 30m mode: wall-clock jump forward must NOT prematurely expire monotonic timer
                    svc.SetTimed(TimeSpan.FromMinutes(30));
                    AssertEqual(KeepAwakeMode.Timed, svc.CurrentState.Mode);
                    AssertEqual(TimeSpan.FromMinutes(30), svc.CurrentState.Duration);
                    wallNow = wallNow.AddHours(2); // simulated NTP jump
                    svc.CheckExpiration();
                    AssertEqual(KeepAwakeMode.Timed, svc.CurrentState.Mode, "Wall-clock jump must not prematurely expire monotonic timer");

                    // Advance monotonic clock 15m -> stays active, then past 30m -> auto-turns Off on SAME worker thread
                    monoNow += TimeSpan.FromMinutes(15);
                    svc.CheckExpiration();
                    AssertEqual(KeepAwakeMode.Timed, svc.CurrentState.Mode, "Should stay active at 15m of 30m");

                    monoNow += TimeSpan.FromMinutes(16);
                    svc.CheckExpiration();
                    AssertEqual(KeepAwakeMode.Off, svc.CurrentState.Mode, "Timed awake must auto-turn Off after monotonic expiration");
                    AssertEqual(workerTid, recorded[^1].ThreadId, "Expiration ES_CONTINUOUS reset must run on same worker thread");
                    AssertEqual(KeepAwakeService.ExecutionState.Continuous, recorded[^1].Flags);

                    // Extreme / invalid timed durations: MaxValue clamps safely, zero/negative turns Off
                    svc.SetTimed(TimeSpan.MaxValue);
                    AssertEqual(KeepAwakeMode.Timed, svc.CurrentState.Mode, "TimeSpan.MaxValue must clamp without throwing");
                    AssertEqual(KeepAwakeService.MaxTimedDuration, svc.CurrentState.Duration);
                    svc.SetTimed(TimeSpan.Zero);
                    AssertEqual(KeepAwakeMode.Off, svc.CurrentState.Mode, "Zero duration must turn Off");
                    svc.SetTimed(TimeSpan.FromSeconds(-10));
                    AssertEqual(KeepAwakeMode.Off, svc.CurrentState.Mode, "Negative duration must stay Off");

                    // Re-enable before Dispose -> Dispose cleanly resets ES_CONTINUOUS and ignores post-dispose calls
                    svc.SetIndefinite(keepScreenOn: true);
                    var countBeforeDispose = recorded.Count;
                    svc.Dispose();
                    AssertTrue(recorded.Count >= countBeforeDispose + 1, "Dispose while active must reset ES_CONTINUOUS");
                    AssertEqual(KeepAwakeService.ExecutionState.Continuous, recorded[^1].Flags);
                    var countAfterDispose = recorded.Count;
                    svc.Dispose();
                    svc.SetIndefinite();
                    svc.SetTimed(TimeSpan.FromMinutes(30));
                    AssertEqual(countAfterDispose, recorded.Count, "Second Dispose and post-dispose calls must be no-ops");
                    AssertTrue(secondSubscriberCount >= 6, "Throwing first subscriber must never block second subscriber");
                }

                // Real short timed auto-expiration via worker thread wait (without manual CheckExpiration)
                using (var autoExpireSvc = new KeepAwakeService(
                    setExecutionState: _ => KeepAwakeService.ExecutionState.Continuous,
                    reassertInterval: TimeSpan.FromMilliseconds(20)))
                {
                    autoExpireSvc.SetTimed(TimeSpan.FromMilliseconds(60));
                    AssertEqual(KeepAwakeMode.Timed, autoExpireSvc.CurrentState.Mode);
                    var deadline = DateTime.UtcNow.AddSeconds(2);
                    while (autoExpireSvc.CurrentState.IsActive && DateTime.UtcNow < deadline)
                    {
                        Thread.Sleep(20);
                    }
                    AssertEqual(KeepAwakeMode.Off, autoExpireSvc.CurrentState.Mode, "Short timed awake must auto-expire on worker thread");
                }

                // Win32 failure (returning ExecutionState.None) must roll back state to Off instead of showing fake badge
                using (var failSvc = new KeepAwakeService(setExecutionState: _ => KeepAwakeService.ExecutionState.None))
                {
                    failSvc.SetIndefinite();
                    AssertEqual(KeepAwakeMode.Off, failSvc.CurrentState.Mode,
                        "Failed SetThreadExecutionState (0) must roll back to Off");
                }

                // Subtle tray icon visual badge verification across ALL 7 themes (light & dark) + Recording + Awake
                foreach (var theme in Enum.GetValues<AppColorTheme>())
                {
                    foreach (var dark in new[] { false, true })
                    {
                        using var bmp = TrayIconService.RenderTrayIconBitmap(theme, dark, isRecording: false, isAwake: true);
                        var dotPx = bmp.GetPixel(25, 6);
                        var ringPx = bmp.GetPixel(25, 1);
                        AssertTrue(ringPx.R < 60 && ringPx.G < 60 && ringPx.B < 60,
                            $"Theme {theme}/{dark} awake badge must have high-contrast dark outer ring, got RGB({ringPx.R},{ringPx.G},{ringPx.B})");
                        if (theme == AppColorTheme.Amber)
                        {
                            AssertTrue(dotPx.G > 160 && dotPx.G > dotPx.R + 70,
                                $"Amber/{dark} awake dot must be high-contrast emerald, got RGB({dotPx.R},{dotPx.G},{dotPx.B})");
                        }
                        else
                        {
                            AssertTrue(dotPx.R > 220 && dotPx.G > 140 && dotPx.B < 90,
                                $"{theme}/{dark} awake dot must be warm amber-gold, got RGB({dotPx.R},{dotPx.G},{dotPx.B})");
                        }
                    }
                }

                using (var normalMono = TrayIconService.RenderTrayIconBitmap(AppColorTheme.Monochrome, false, isRecording: false, isAwake: false))
                using (var recAwakeMono = TrayIconService.RenderTrayIconBitmap(AppColorTheme.Monochrome, false, isRecording: true, isAwake: true))
                {
                    var offPixel = normalMono.GetPixel(25, 6);
                    var bothTopPixel = recAwakeMono.GetPixel(25, 6);
                    var bothBottomPixel = recAwakeMono.GetPixel(23, 23);

                    AssertTrue(Math.Abs(offPixel.R - offPixel.B) <= 10,
                        $"Normal Monochrome top-right corner should be neutral gray, got RGB({offPixel.R},{offPixel.G},{offPixel.B})");
                    AssertTrue(bothTopPixel.R > 220 && bothTopPixel.G > 140 && bothTopPixel.B < 90,
                        "Recording + Awake must preserve top-right awake dot");
                    AssertTrue(bothBottomPixel.R > 210 && bothBottomPixel.G < 90 && bothBottomPixel.B < 90,
                        "Recording + Awake must preserve bottom-right red recording dot");
                }

                // FormatRemainingDuration & BuildTooltipText edge cases (30s < 1 min, TimeSpan.MaxValue no overflow, <= 63 chars)
                var origLang = L.CurrentLanguage;
                try
                {
                    var baseTime = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
                    var timed90m = new KeepAwakeState(KeepAwakeMode.Timed, KeepScreenOn: true, ExpiresAtUtc: baseTime.AddMinutes(90), Duration: TimeSpan.FromMinutes(90));
                    var timedSys45m = new KeepAwakeState(KeepAwakeMode.Timed, KeepScreenOn: false, ExpiresAtUtc: baseTime.AddMinutes(45), Duration: TimeSpan.FromMinutes(45));
                    var indefScreen = new KeepAwakeState(KeepAwakeMode.Indefinite, KeepScreenOn: true, ExpiresAtUtc: null);
                    var indefSys = new KeepAwakeState(KeepAwakeMode.Indefinite, KeepScreenOn: false, ExpiresAtUtc: null);

                    L.SetLanguage("zh-CN");
                    AssertEqual("< 1 分钟", TrayIconService.FormatRemainingDuration(TimeSpan.FromSeconds(30)), "30s must format as '< 1 分钟'");
                    AssertEqual("< 1 分钟", TrayIconService.FormatRemainingDuration(TimeSpan.Zero));
                    AssertEqual("< 1 分钟", TrayIconService.FormatRemainingDuration(null));
                    AssertEqual("2 小时", TrayIconService.FormatRemainingDuration(TimeSpan.FromHours(2)));
                    AssertEqual("45 分钟", TrayIconService.FormatRemainingDuration(TimeSpan.FromMinutes(45)));
                    var maxDurStr = TrayIconService.FormatRemainingDuration(TimeSpan.MaxValue);
                    AssertTrue(maxDurStr.Contains("小时", StringComparison.Ordinal), $"TimeSpan.MaxValue must not overflow int: {maxDurStr}");

                    AssertEqual("TrayText", TrayIconService.BuildTooltipText(RecordingState.Idle, new KeepAwakeState(KeepAwakeMode.Off, true, null), baseTime));
                    var zhTimed = TrayIconService.BuildTooltipText(RecordingState.Idle, timed90m, baseTime);
                    AssertTrue(zhTimed.Contains("1 小时 30 分钟", StringComparison.Ordinal) && zhTimed.Length <= 63, $"Unexpected zh timed tooltip: {zhTimed}");
                    var zhSysTimed = TrayIconService.BuildTooltipText(RecordingState.Idle, timedSys45m, baseTime);
                    AssertTrue(zhSysTimed.Contains("防休眠", StringComparison.Ordinal) && zhSysTimed.Contains("45 分钟", StringComparison.Ordinal) && zhSysTimed.Length <= 63,
                        $"Unexpected zh system timed tooltip: {zhSysTimed}");
                    var zhPausedAwake = TrayIconService.BuildTooltipText(RecordingState.Paused, indefScreen, baseTime);
                    AssertTrue(zhPausedAwake.Contains("暂停", StringComparison.Ordinal) && zhPausedAwake.Contains("常亮", StringComparison.Ordinal) && zhPausedAwake.Length <= 63,
                        $"Unexpected zh paused+awake tooltip: {zhPausedAwake}");

                    L.SetLanguage("en-US");
                    AssertEqual("<1m", TrayIconService.FormatRemainingDuration(TimeSpan.FromSeconds(30)), "30s must format as '<1m'");
                    var enTimed = TrayIconService.BuildTooltipText(RecordingState.Idle, timed90m, baseTime);
                    AssertTrue(enTimed.Contains("1h 30m", StringComparison.Ordinal) && enTimed.Length <= 63, $"Unexpected en timed tooltip: {enTimed}");
                    var enSys = TrayIconService.BuildTooltipText(RecordingState.Idle, indefSys, baseTime);
                    AssertTrue(enSys.Contains("System Awake", StringComparison.Ordinal) && enSys.Length <= 63, $"Unexpected en system awake tooltip: {enSys}");

                    // TrayIconService live instantiation, state updates, and idempotent Dispose safety
                    var tray = new TrayIconService();
                    tray.SetKeepAwakeState(timed90m);
                    tray.SetRecordingState(RecordingState.Recording);
                    tray.Dispose();
                    tray.Dispose(); // idempotent
                    tray.SetKeepAwakeState(indefScreen); // post-dispose must not throw
                }
                finally
                {
                    L.SetLanguage(origLang);
                }
            });
        });

        await RunTest("Text Extractor: DPI Crop Geometry, Hotkey Conflict Guard, Settings UI & Silent/Window OCR", async () =>
        {
            // 1. Pure geometry tests (100% DPI, 150% DPI scaling, reversed drag, clamping, minimum drag threshold)
            var rect100 = ScreenCaptureGeometry.ComputePhysicalCropRect(100, 50, 300, 170, 1920, 1080, 1920, 1080);
            AssertTrue(rect100.HasValue, "100% DPI crop rect must be non-null");
            AssertEqual(new System.Drawing.Rectangle(100, 50, 200, 120), rect100!.Value, "100% DPI crop rect mismatch");

            var rect150Reversed = ScreenCaptureGeometry.ComputePhysicalCropRect(
                startX: 400, startY: 300, endX: 100, endY: 100,
                surfaceWidth: 1280, surfaceHeight: 720,
                bitmapWidth: 1920, bitmapHeight: 1080);
            AssertTrue(rect150Reversed.HasValue, "150% DPI reversed drag must succeed");
            AssertEqual(new System.Drawing.Rectangle(150, 150, 450, 300), rect150Reversed!.Value, "150% DPI scaled rect mismatch");

            var rectClamped = ScreenCaptureGeometry.ComputePhysicalCropRect(-40, -10, 1320, 760, 1280, 720, 1920, 1080);
            AssertTrue(rectClamped.HasValue, "Out-of-bounds drag must clamp to monitor bounds");
            AssertEqual(new System.Drawing.Rectangle(0, 0, 1920, 1080), rectClamped!.Value, "Clamped rect mismatch");

            var tinyClick = ScreenCaptureGeometry.ComputePhysicalCropRect(200, 200, 202, 203, 1920, 1080, 1920, 1080);
            AssertTrue(tinyClick is null, "Tiny accidental clicks (< 6px) must return null");

            // 2. EncodeCroppedPng exact dimensions and pixel integrity
            byte[] croppedPng;
            using (var srcBmp = new System.Drawing.Bitmap(120, 80, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(srcBmp))
                {
                    g.Clear(System.Drawing.Color.White);
                    using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 24, 24, 27));
                    g.FillRectangle(brush, 20, 10, 60, 40);
                }

                croppedPng = ScreenCaptureGeometry.EncodeCroppedPng(srcBmp, new System.Drawing.Rectangle(20, 10, 60, 40));
            }

            using (var verifyMs = new MemoryStream(croppedPng))
            using (var verifyBmp = new System.Drawing.Bitmap(verifyMs))
            {
                AssertEqual(60, verifyBmp.Width, "Cropped PNG width must match selection");
                AssertEqual(40, verifyBmp.Height, "Cropped PNG height must match selection");
                var centerPx = verifyBmp.GetPixel(30, 20);
                AssertEqual(24, centerPx.R, "Cropped PNG center pixel R mismatch");
                AssertEqual(27, centerPx.B, "Cropped PNG center pixel B mismatch");
                AssertEqual(255, centerPx.A, "Screen capture PNG must remain fully opaque");
            }

            // 3. Settings defaults, Clone, Persistence & Hotkey conflict helper
            var defaultSettings = new AppSettings();
            AssertTrue(defaultSettings.TextExtractorHotKeyEnabled, "TextExtractorHotKeyEnabled should default to true");
            AssertEqual("Ctrl+Alt+O", defaultSettings.TextExtractorHotKey, "Default TextExtractorHotKey mismatch");
            AssertTrue(defaultSettings.TextExtractorAutoCopy, "TextExtractorAutoCopy should default to true");
            AssertTrue(!defaultSettings.TextExtractorOpenWindow, "TextExtractorOpenWindow should default to false");

            defaultSettings.TextExtractorHotKey = "Win+Shift+T";
            defaultSettings.TextExtractorOpenWindow = true;
            var cloned = defaultSettings.Clone();
            AssertEqual("Win+Shift+T", cloned.TextExtractorHotKey, "Clone must preserve TextExtractorHotKey");
            AssertTrue(cloned.TextExtractorOpenWindow, "Clone must preserve TextExtractorOpenWindow");

            AssertTrue(GlobalHotKeyManager.AreSameHotKey("Ctrl+Alt+T", "Alt+Ctrl+t"), "Reordered equivalent hotkeys must be detected as equal");
            AssertTrue(!GlobalHotKeyManager.AreSameHotKey("Ctrl+Alt+T", "Ctrl+Alt+O"), "Distinct hotkeys must not match");

            // 4. End-to-end MainWindow Text Extractor (background silent mode + Shift open-window mode) & SettingsWindow UI
            var port = GetFreePort();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            var ocrRequests = 0;
            var serverCts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync(); }
                    catch { break; }

                    Interlocked.Increment(ref ocrRequests);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                    var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Extracted screen text 42\"}}]}\n\ndata: [DONE]\n\n";
                    var payload = Encoding.UTF8.GetBytes(sse);
                    await ctx.Response.OutputStream.WriteAsync(payload);
                    ctx.Response.Close();
                }
            });

            var tempDir = Path.Combine(Path.GetTempPath(), $"TrayText-extractor-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                await RunOnStaThread(() =>
                {
                    var settingsSvc = new SettingsService(tempDir);
                    using var histSvc = new HistoryService(tempDir);
                    using var recSvc = new RecordingHistoryService(tempDir);
                    recSvc.Load();

                    var settings = new AppSettings
                    {
                        BaseUrl = $"http://127.0.0.1:{port}/v1",
                        ApiKey = "sk-test",
                        Model = "gpt-4o",
                        OcrProvider = OcrProvider.SameAsCurrent,
                        ProxyMode = ProxyMode.Direct,
                        HasCompletedInitialSetup = true,
                        UiLanguage = "zh-CN",
                        TextExtractorHotKeyEnabled = true,
                        TextExtractorHotKey = "Ctrl+Alt+O",
                        TextExtractorAutoCopy = true,
                        TextExtractorOpenWindow = false,
                        HistoryRetentionDays = 30,
                        PersistHistory = true
                    };
                    settingsSvc.SaveSettings(settings);

                    var actions = TextAction.CreateDefaults("zh-CN");
                    using var ai = new OpenAiCompatibleClient();
                    var updSvc = new UpdateService();
                    var win = new MainWindow(settingsSvc, histSvc, ai, updSvc, settings, actions, recSvc);

                    TrayBalloonArgs? lastBalloon = null;
                    win.TrayBalloonRequested += (_, args) => lastBalloon = args;

                    try
                    {
                        // A. Silent background capture (window not shown) -> extracts text, logs History, pops balloon, does NOT open window
                        win.ScreenCaptureProviderOverride = (_, _) => Task.FromResult(
                            new ScreenCaptureResult(Cancelled: false, PngBytes: croppedPng, PixelWidth: 60, PixelHeight: 40, ForceOpenMainWindow: false));

                        var bgTask = win.StartScreenTextExtractionAsync(initiatedFromMainWindow: false);
                        while (!bgTask.IsCompleted)
                        {
                            PumpDispatcher();
                            Thread.Sleep(15);
                        }
                        bgTask.GetAwaiter().GetResult();

                        AssertTrue(!win.IsVisible, "Silent background Text Extractor must keep MainWindow hidden");
                        AssertEqual(1, Interlocked.CompareExchange(ref ocrRequests, 0, 0), "OCR endpoint must be called once");
                        AssertEqual(1, histSvc.Count, "Background Text Extractor must save extracted text to History");
                        AssertTrue(lastBalloon is { } balloon && balloon.Message.Contains("Extracted screen text 42", StringComparison.Ordinal),
                            $"Expected tray balloon with extracted text preview, got: {lastBalloon?.Message}");

                        // B. Cancelled capture must be a clean no-op
                        win.ScreenCaptureProviderOverride = (_, _) => Task.FromResult(ScreenCaptureResult.CancelResult);
                        var cancelTask = win.StartScreenTextExtractionAsync(initiatedFromMainWindow: false);
                        while (!cancelTask.IsCompleted)
                        {
                            PumpDispatcher();
                            Thread.Sleep(15);
                        }
                        cancelTask.GetAwaiter().GetResult();
                        AssertEqual(1, Interlocked.CompareExchange(ref ocrRequests, 0, 0), "Cancelled capture must not invoke OCR");

                        // C. SettingsWindow loads Text Extractor controls cleanly
                        var sw = new SettingsWindow(settings, actions, ai, updSvc, histSvc, "1.0.30", initialSectionIndex: SettingsWindow.SectionGeneral);
                        var hkCheck = (CheckBox)sw.FindName("TextExtractorHotKeyCheckBox")!;
                        var hkBox = (TextBox)sw.FindName("TextExtractorHotKeyRecorderTextBox")!;
                        var autoCopyCheck = (CheckBox)sw.FindName("TextExtractorAutoCopyCheckBox")!;
                        var openWinCheck = (CheckBox)sw.FindName("TextExtractorOpenWindowCheckBox")!;
                        AssertEqual(true, hkCheck.IsChecked, "SettingsWindow TextExtractorHotKeyCheckBox should be checked");
                        AssertEqual("Ctrl+Alt+O", hkBox.Text, "SettingsWindow TextExtractorHotKeyRecorderTextBox mismatch");
                        AssertEqual(true, autoCopyCheck.IsChecked, "SettingsWindow TextExtractorAutoCopyCheckBox should be checked");
                        AssertEqual(false, openWinCheck.IsChecked, "SettingsWindow TextExtractorOpenWindowCheckBox should be unchecked");
                        sw.Close();

                        // D. Auto-copy disabled must not claim that the result was copied to the clipboard
                        settings.TextExtractorAutoCopy = false;
                        lastBalloon = null;
                        win.ScreenCaptureProviderOverride = (_, _) => Task.FromResult(
                            new ScreenCaptureResult(Cancelled: false, PngBytes: croppedPng, PixelWidth: 60, PixelHeight: 40, ForceOpenMainWindow: false));
                        var noCopyTask = win.StartScreenTextExtractionAsync(initiatedFromMainWindow: false);
                        while (!noCopyTask.IsCompleted)
                        {
                            PumpDispatcher();
                            Thread.Sleep(15);
                        }
                        noCopyTask.GetAwaiter().GetResult();

                        AssertEqual(2, Interlocked.CompareExchange(ref ocrRequests, 0, 0), "No-copy OCR must call the endpoint once more");
                        AssertEqual(2, histSvc.Count, "No-copy OCR must still save history");
                        AssertTrue(lastBalloon is { } noCopyBalloon &&
                                   noCopyBalloon.Title == L.Get("Main.ScreenOcrBalloonNotCopiedTitle") &&
                                   noCopyBalloon.Message.Contains("Extracted screen text 42", StringComparison.Ordinal) &&
                                   !noCopyBalloon.Message.Contains("复制到剪贴板", StringComparison.Ordinal),
                            $"Auto-copy disabled must use a non-copy balloon, got: {lastBalloon?.Title} / {lastBalloon?.Message}");
                    }
                    finally
                    {
                        win.PrepareForExit();
                        win.Close();
                    }
                });
            }
            finally
            {
                serverCts.Cancel();
                try { listener.Stop(); } catch { }
                try { await serverTask; } catch { }
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        });

        Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    private static void SaveTestPng(string path, int width, int height)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            dc.DrawRectangle(Brushes.DarkRed, null, new Rect(10, 10, Math.Max(10, width - 20), Math.Max(10, height - 20)));
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static Task RunOnStaThread(Action action)
    {
        var tcs = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static void AssertEqual<T>(T expected, T actual, string? msg = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"{msg ?? "Assertion failed"}: expected '{expected}', got '{actual}'");
        }
    }

    private static void AssertTrue(bool condition, string msg)
    {
        if (!condition) throw new Exception(msg);
    }

    private sealed class FakeAudioPlaybackEngine : IAudioPlaybackEngine
    {
        public event EventHandler? PlaybackEnded;
        public event EventHandler<string>? PlaybackFailed;

        public string? OpenedPath { get; private set; }
        public int OpenCount { get; private set; }
        public int PlayCount { get; private set; }
        public int PauseCount { get; private set; }
        public int CloseCount { get; private set; }
        public bool IsClosed { get; private set; } = true;
        public TimeSpan Position { get; set; }
        public TimeSpan Duration { get; set; }

        public int SeekCount { get; private set; }
        public TimeSpan LastSeekPosition { get; private set; }
        public List<string> Calls { get; } = [];
        public Exception? OpenException { get; set; }
        public Exception? PlayException { get; set; }

        public void Open(string filePath)
        {
            OpenCount++;
            if (OpenException is not null)
            {
                throw OpenException;
            }

            OpenedPath = filePath;
            IsClosed = false;
            Position = TimeSpan.Zero;
            Calls.Add("Open");
        }

        public void Play()
        {
            PlayCount++;
            if (PlayException is not null)
            {
                throw PlayException;
            }

            Calls.Add("Play");
        }

        public void Pause()
        {
            PauseCount++;
            Calls.Add("Pause");
        }

        public void Close()
        {
            CloseCount++;
            IsClosed = true;
            Position = TimeSpan.Zero;
        }

        public void Seek(TimeSpan position)
        {
            SeekCount++;
            LastSeekPosition = position;
            Position = position;
            Calls.Add($"Seek:{position.TotalSeconds:F1}");
        }

        public void Dispose()
        {
        }

        public void RaiseEnded() => PlaybackEnded?.Invoke(this, EventArgs.Empty);

        public void RaiseFailed(string message) => PlaybackFailed?.Invoke(this, message);
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
