using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StorageViewer.Tests;

/// <summary>
/// run.ps1 (the "irm ... | iex" launcher), run for real in PowerShell against a local stand-in for
/// GitHub, plus checks that it only does what it says.
/// </summary>
public class LauncherScriptTests
{
    private static readonly string Script = Repo.Read("run.ps1");

    // ------------------------------------------------------------ what the script is allowed to do

    [Fact]
    public void The_readme_one_liner_matches_the_script_and_its_repository()
    {
        var readmeLine = Regex.Match(Repo.Read("README.md"), @"irm (\S+) \| iex");
        var headerLine = Regex.Match(Script, @"irm (\S+) \| iex");
        var repo = Regex.Match(Script, @"\$repo\s*=\s*'([^']+)'").Groups[1].Value;

        Assert.True(readmeLine.Success && headerLine.Success);
        Assert.Equal(readmeLine.Groups[1].Value, headerLine.Groups[1].Value);
        Assert.Equal($"https://raw.githubusercontent.com/{repo}/main/run.ps1", readmeLine.Groups[1].Value);
    }

    [Fact]
    public void The_script_is_plain_ascii()
    {
        // Windows PowerShell 5.1 can mis-decode non-ASCII text fetched with irm, which would break iex.
        Assert.All(Script, c => Assert.True(c < 128, $"Non-ASCII character U+{(int)c:X4} in run.ps1"));
    }

    [Fact]
    public void The_script_only_talks_to_this_repository_on_GitHub_over_https()
    {
        var repo = Regex.Match(Script, @"\$repo\s*=\s*'([^']+)'").Groups[1].Value;
        var code = string.Join('\n', Script.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
        var urls = Regex.Matches(code, @"\w+://[^""'\s]+").Select(m => m.Value).ToList();

        Assert.NotEmpty(urls);
        Assert.All(urls, u => Assert.Matches(@"^https://(api\.)?github\.com/(repos/)?\$repo/", u));
        Assert.Equal("xingtianma/storage-viewer", repo);
    }

    [Theory]
    [InlineData(@"Set-ExecutionPolicy")]
    [InlineData(@"-Verb\s+RunAs")]
    [InlineData(@"\b(Invoke-Expression|iex)\b")]
    [InlineData(@"\b(HKLM|HKCU|HKEY_)")]
    [InlineData(@"\b(New|Set|Remove)-ItemProperty\b")]
    [InlineData(@"\b(Add|Set)-MpPreference\b")]          // Defender exclusions
    [InlineData(@"\b(schtasks|Register-ScheduledTask|New-Service|sc\.exe)\b")]
    [InlineData(@"\bStart-Process\b(?!\s+\$exe\s*$)")]   // only ever starts the downloaded app
    [InlineData(@"\bRemove-Item\b(?!\s+\$tmp\b)")]       // only ever removes its own half-finished download
    [InlineData(@"\[Environment\]::SetEnvironmentVariable|\$env:\w+\s*=")]
    public void The_script_does_nothing_risky(string forbidden)
        => AssertNotInCode(forbidden);

    /// <summary>
    /// Cmdlets from script modules that disappear when Windows PowerShell is started from PowerShell 7
    /// (it inherits PowerShell 7's module path). Found by CI: Get-FileHash broke the checksum check there.
    /// </summary>
    [Theory]
    [InlineData(@"\bGet-FileHash\b")]
    [InlineData(@"\b(Expand-Archive|Compress-Archive)\b")]
    public void The_script_avoids_cmdlets_missing_in_some_PowerShell_setups(string forbidden)
        => AssertNotInCode(forbidden);

    private static void AssertNotInCode(string forbidden)
    {
        var code = string.Join('\n', Script.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
        Assert.DoesNotMatch(new Regex(forbidden, RegexOptions.IgnoreCase | RegexOptions.Multiline), code);
    }

    [Fact]
    public void The_script_only_writes_inside_its_own_folder()
    {
        Assert.Contains("$dir     = Join-Path $env:LOCALAPPDATA 'StorageViewer'", Script);
        var targets = Regex.Matches(Script, @"(-OutFile|Set-Content|Move-Item\s+\$tmp)\s+(\$\w+)").Select(m => m.Groups[2].Value).Distinct().ToList();
        Assert.All(targets, t => Assert.Contains(t, new[] { "$tmp", "$tagFile", "$exe" }));
        Assert.Contains("$exe     = Join-Path $dir", Script);
        Assert.Contains("$tagFile = Join-Path $dir", Script);
        Assert.Contains("$tmp = \"$exe.download\"", Script);
    }

    // ------------------------------------------------------------ running it

    public static IEnumerable<object[]> Shells() => new[] { new object[] { "powershell" }, new object[] { "pwsh" } };

    [Theory]
    [MemberData(nameof(Shells))]
    public void Parses_without_errors(string shell)
    {
        using var h = new Harness(shell);
        var r = h.RunRaw($"$e = $null; [void][System.Management.Automation.Language.Parser]::ParseFile('{Repo.PathOf("run.ps1")}', [ref]$null, [ref]$e); if ($e.Count) {{ $e | ForEach-Object {{ $_.ToString() }}; exit 1 }} 'OK'");
        Has("OK", r);
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void First_run_downloads_verifies_and_starts_the_app(string shell)
    {
        using var h = new Harness(shell);
        h.Release("v1.0.0", "build one");

        var r = h.Run();

        Assert.Equal("build one", h.InstalledContent());
        Assert.Equal("v1.0.0", h.InstalledTag());
        Has("STARTED:" + h.Exe, r);
        Assert.Equal(1, h.Server.Downloads);
        Assert.False(File.Exists(h.Exe + ".download"));
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void Later_runs_do_not_download_again_when_up_to_date(string shell)
    {
        using var h = new Harness(shell);
        h.Release("v1.0.0", "build one");
        h.Run();
        h.Run();

        Assert.Equal(1, h.Server.Downloads);
        Has("STARTED:", h.Run());
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void A_new_release_replaces_the_old_copy(string shell)
    {
        using var h = new Harness(shell);
        h.Release("v1.0.0", "build one");
        h.Run();
        h.Release("v1.1.0", "build two");

        var r = h.Run();

        Assert.Equal("build two", h.InstalledContent());
        Assert.Equal("v1.1.0", h.InstalledTag());
        Has("STARTED:", r);
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void A_corrupted_update_is_rejected_and_the_old_copy_kept(string shell)
    {
        using var h = new Harness(shell);
        h.Release("v1.0.0", "build one");
        h.Run();
        h.Release("v1.1.0", "build two", digestOf: "something else");

        var r = h.Run();

        Has("checksum mismatch", r);
        Assert.Equal("build one", h.InstalledContent());
        Assert.Equal("v1.0.0", h.InstalledTag());
        Has("STARTED:", r);
        Assert.False(File.Exists(h.Exe + ".download"));
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void A_corrupted_first_download_is_never_run(string shell)
    {
        using var h = new Harness(shell);
        h.Release("v1.0.0", "tampered", digestOf: "the real build");

        var r = h.Run();

        Has("Download failed", r);
        Lacks("STARTED:", r);
        Assert.False(File.Exists(h.Exe));
        Assert.False(File.Exists(h.Exe + ".download"));
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void Releases_without_a_published_checksum_still_work(string shell)
    {
        using var h = new Harness(shell);
        h.Release("v1.0.0", "build one", digestOf: null);

        Has("STARTED:", h.Run());
        Assert.Equal("build one", h.InstalledContent());
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void If_GitHub_is_unreachable_the_existing_copy_starts(string shell)
    {
        using var h = new Harness(shell);
        h.Release("v1.0.0", "build one");
        h.Run();
        h.Server.ApiDown = true;

        var r = h.Run();

        Has("Couldn't check GitHub", r);
        Has("STARTED:", r);
        Assert.Equal(1, h.Server.Downloads);
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void If_the_API_is_down_on_first_run_the_direct_link_is_used(string shell)
    {
        using var h = new Harness(shell);
        h.Server.ApiDown = true;
        h.Server.Direct = Encoding.UTF8.GetBytes("direct build");

        var r = h.Run();

        Assert.Equal("direct build", h.InstalledContent());
        Has("STARTED:", r);
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void If_nothing_can_be_downloaded_it_says_so_and_starts_nothing(string shell)
    {
        using var h = new Harness(shell);
        h.Server.ApiDown = true;

        var r = h.Run();

        Has("Download failed", r);
        Lacks("STARTED:", r);
        Assert.False(File.Exists(h.Exe));
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void Works_when_piped_into_iex_and_leaves_no_variables_behind(string shell)
    {
        using var h = new Harness(shell);
        h.Release("v1.0.0", "build one");

        var r = h.RunRaw($"Get-Content -Raw '{h.ScriptPath}' | Invoke-Expression; foreach ($v in 'exe','dir','repo','tag','url','sha','api') {{ if (Get-Variable $v -ErrorAction SilentlyContinue) {{ \"LEAKED:$v\" }} }}");

        Has("STARTED:", r);
        Lacks("LEAKED:", r);
        Assert.Equal("build one", h.InstalledContent());
    }

    // Fail with the script's whole output, so a CI failure shows what PowerShell actually said.
    private static void Has(string text, (int Exit, string Output) r) =>
        Assert.True(r.Output.Contains(text), $"Expected '{text}' in the output (exit code {r.Exit}):\n{r.Output}");

    private static void Lacks(string text, (int Exit, string Output) r) =>
        Assert.False(r.Output.Contains(text), $"Didn't expect '{text}' in the output (exit code {r.Exit}):\n{r.Output}");

    // ------------------------------------------------------------ harness

    /// <summary>A copy of run.ps1 pointed at a local server and a scratch install folder; starting the app is replaced by a marker.</summary>
    private sealed class Harness : IDisposable
    {
        private readonly TempDir _temp;
        private readonly string _shell;
        public FakeGitHub Server { get; }
        public string ScriptPath { get; }
        public string Exe => _temp.P("install", "StorageViewer.exe");

        public Harness(string shell)
        {
            // Check before creating anything: a skip here means Dispose never runs.
            if (shell == "pwsh" && !OnPath("pwsh.exe")) Assert.Skip("PowerShell 7 (pwsh) isn't installed.");
            _shell = shell;
            _temp = new TempDir();
            Server = new FakeGitHub();

            var s = Script;
            s = Replace(s, "$api     = \"https://api.github.com/repos/$repo/releases/latest\"", $"$api     = '{Server.Url}api'");
            s = Replace(s, "$direct  = \"https://github.com/$repo/releases/latest/download/StorageViewer.exe\"", $"$direct  = '{Server.Url}direct'");
            s = Replace(s, "Join-Path $env:LOCALAPPDATA 'StorageViewer'", $"'{_temp.P("install")}'");
            s = Replace(s, "Start-Process $exe", "Write-Host \"STARTED:$exe\"");
            ScriptPath = _temp.P("run-under-test.ps1");
            File.WriteAllText(ScriptPath, s);
        }

        private static string Replace(string s, string anchor, string with)
        {
            int count = Regex.Matches(s, Regex.Escape(anchor)).Count;
            Assert.True(count == 1, $"run.ps1 changed: expected exactly one '{anchor}' (found {count}); update the test harness.");
            return s.Replace(anchor, with);
        }

        public void Release(string tag, string content, string? digestOf = "same")
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            var digestSource = digestOf == "same" ? bytes : digestOf == null ? null : Encoding.UTF8.GetBytes(digestOf);
            Server.Exe = bytes;
            Server.Api = JsonSerializer.Serialize(new
            {
                tag_name = tag,
                assets = new object[]
                {
                    new { name = "StorageViewer.exe", browser_download_url = Server.Url + "exe",
                          digest = digestSource == null ? null : "sha256:" + Convert.ToHexString(SHA256.HashData(digestSource)).ToLowerInvariant() },
                    new { name = "other.zip", browser_download_url = Server.Url + "nope", digest = (string?)null },
                },
            });
        }

        private string _lastOutput = "";

        public string InstalledContent() =>
            File.Exists(Exe) ? File.ReadAllText(Exe) : throw new Xunit.Sdk.XunitException("Nothing was installed. Last PowerShell output:\n" + _lastOutput);
        public string InstalledTag() => File.ReadAllText(_temp.P("install", "version.txt")).Trim();

        public (int Exit, string Output) Run() => Start("-File", ScriptPath);

        public (int Exit, string Output) RunRaw(string command)
        {
            var wrapper = _temp.P($"wrapper-{Guid.NewGuid():N}.ps1");
            File.WriteAllText(wrapper, command);
            return Start("-File", wrapper);
        }

        private (int, string) Start(params string[] args)
        {
            var psi = new ProcessStartInfo(_shell + ".exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass" }.Concat(args)) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(120_000)) { p.Kill(true); throw new TimeoutException("PowerShell didn't finish in 2 minutes."); }
            _lastOutput = stdout.Result + stderr.Result;
            return (p.ExitCode, _lastOutput);
        }

        private static bool OnPath(string exe) =>
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Any(d => d.Length > 0 && File.Exists(Path.Combine(d.Trim(), exe)));

        public void Dispose()
        {
            Server.Dispose();
            _temp.Dispose();
        }
    }

    /// <summary>A tiny HTTP server standing in for api.github.com and the release download.</summary>
    private sealed class FakeGitHub : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        public string Url { get; }
        public volatile string? Api;
        public volatile byte[]? Exe, Direct;
        public volatile bool ApiDown;
        private int _downloads;
        public int Downloads => Volatile.Read(ref _downloads);

        public FakeGitHub()
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            _ = Task.Run(Loop);
        }

        private async Task Loop()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch { return; }
                _ = Task.Run(() => Serve(client));
            }
        }

        private void Serve(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                var requestLine = reader.ReadLine() ?? "";
                while (!string.IsNullOrEmpty(reader.ReadLine())) { } // skip headers
                var path = requestLine.Split(' ').ElementAtOrDefault(1) ?? "/";

                (int code, string type, byte[]? body) = path switch
                {
                    "/api" when ApiDown => (503, "text/plain", Encoding.ASCII.GetBytes("down")),
                    "/api" when Api != null => (200, "application/json", Encoding.UTF8.GetBytes(Api)),
                    "/exe" when Exe != null => (200, "application/octet-stream", Exe),
                    "/direct" when Direct != null => (200, "application/octet-stream", Direct),
                    _ => (404, "text/plain", Encoding.ASCII.GetBytes("not found")),
                };
                if (code == 200 && path is "/exe" or "/direct") Interlocked.Increment(ref _downloads);

                var head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {code} {(code == 200 ? "OK" : "Error")}\r\nContent-Type: {type}\r\nContent-Length: {body!.Length}\r\nConnection: close\r\n\r\n");
                stream.Write(head);
                stream.Write(body);
                stream.Flush();
                // Close politely (FIN, then wait for the client to hang up) so no response bytes are lost to a reset.
                client.Client.Shutdown(SocketShutdown.Send);
                client.ReceiveTimeout = 5000;
                var sink = new byte[1024];
                while (stream.Read(sink, 0, sink.Length) > 0) { }
            }
            catch { /* client went away */ }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
