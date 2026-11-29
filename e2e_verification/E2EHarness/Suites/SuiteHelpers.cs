using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using E2EHarness.Context;
using E2EHarness.Crypto;
using E2EHarness.Mocks;
using E2EHarness.Models;

namespace E2EHarness.Suites;

internal static class SuiteHelpers
{
    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public sealed record HandshakeOutcome(
        ClientWebSocket WebSocket,
        SyncWireCrypto.SyncWireSessionCrypto Crypto,
        string SessionToken,
        string SasCode,
        string ClientDeviceId,
        SyncWireCrypto.IdentityKeyPair ClientIdentityKeys,
        KeyExchangeS2C ServerResponse,
        SessionInitPayload SessionInit,
        bool OwnsIdentityKeys) : IDisposable
    {
        public void Dispose()
        {
            try { WebSocket.Dispose(); } catch { }
            try { Crypto.Dispose(); } catch { }
            if (OwnsIdentityKeys)
            {
                try { ClientIdentityKeys.Dispose(); } catch { }
            }
        }
    }

    public static async Task<HandshakeOutcome> PerformClientHandshakeAsync(
        LoopbackMockPeer peer,
        string? clientDeviceId = null,
        string clientDeviceName = "WinTestClient",
        SyncWireCrypto.IdentityKeyPair? existingIdentity = null,
        CancellationToken ct = default)
    {
        var ownsIdentity = existingIdentity == null;
        var idKey = existingIdentity ?? new SyncWireCrypto.IdentityKeyPair();
        var crypto = new SyncWireCrypto.SyncWireSessionCrypto();
        ClientWebSocket? ws = null;
        try
        {
            crypto.GenerateKeyPair();
            var devId = clientDeviceId ?? Guid.NewGuid().ToString("D");
            var clientPub = crypto.GetPublicKeyBase64();
            var clientNonce = SyncWireCrypto.GenerateNonceBase64();

            var c2s = new KeyExchangeC2S
            {
                DeviceId = devId,
                DeviceName = clientDeviceName,
                PubKey = clientPub,
                IdentityPubKey = idKey.PublicKeySpkiBase64,
                ClientNonce = clientNonce,
                Signature = idKey.SignData(SyncWireCrypto.BuildC2STranscript(
                    devId, clientPub, idKey.PublicKeySpkiBase64, clientNonce))
            };

            ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri(peer.WsUrl), ct);
            await SendTextAsync(ws, JsonSerializer.Serialize(c2s), ct);

            var s2cJson = await ReceiveTextAsync(ws, ct)
                ?? throw new CheckAssertionException("Server closed WebSocket instead of sending S2C key_exchange.");
            var s2c = JsonSerializer.Deserialize<KeyExchangeS2C>(s2cJson, JsonOpts)
                ?? throw new CheckAssertionException("Failed to deserialize S2C key_exchange.");

            CheckRunner.AssertTrue(string.IsNullOrEmpty(s2c.SessionToken),
                "S2C key_exchange leaked plaintext sessionToken.");

            var s2cTranscript = SyncWireCrypto.BuildS2CTranscript(
                s2c.DeviceId, s2c.PubKey, clientPub, s2c.IdentityPubKey,
                clientNonce, s2c.ServerNonce, s2c.NetworkMode);

            CheckRunner.AssertTrue(
                SyncWireCrypto.VerifySignature(s2c.IdentityPubKey, s2cTranscript, s2c.Signature),
                "S2C ECDSA signature failed verification.");

            crypto.DeriveSharedSecret(s2c.PubKey);
            var sas = SyncWireCrypto.ComputeSasCode(
                clientPub, s2c.PubKey, idKey.PublicKeySpkiBase64, s2c.IdentityPubKey);

            var envJson = await ReceiveTextAsync(ws, ct)
                ?? throw new CheckAssertionException("Missing encrypted session_init frame.");
            var env = JsonSerializer.Deserialize<EncryptedEnvelope>(envJson, JsonOpts)
                ?? throw new CheckAssertionException("Invalid session_init envelope.");
            CheckRunner.AssertEqual("encrypted", env.Type, "session_init must arrive inside an 'encrypted' envelope");

            var innerJson = crypto.DecryptString(env.Payload);
            var init = JsonSerializer.Deserialize<SessionInitPayload>(innerJson, JsonOpts)
                ?? throw new CheckAssertionException("Failed to deserialize session_init payload.");
            CheckRunner.AssertTrue(!string.IsNullOrWhiteSpace(init.SessionToken),
                "session_init lacked a sessionToken.");

            return new HandshakeOutcome(ws, crypto, init.SessionToken, sas, devId, idKey, s2c, init, ownsIdentity);
        }
        catch
        {
            ws?.Dispose();
            crypto.Dispose();
            if (ownsIdentity) idKey.Dispose();
            throw;
        }
    }

    public static async Task SendTextAsync(WebSocket ws, string text, CancellationToken ct)
    {
        await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);
    }

    public static async Task<string?> ReceiveTextAsync(WebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var res = await ws.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, res.Count);
            if (res.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    public static async Task<(WebSocketReceiveResult Result, string? Text)> ReceiveFrameOrCloseAsync(
        WebSocket ws, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var res = await ws.ReceiveAsync(buf, timeoutCts.Token);
            if (res.MessageType == WebSocketMessageType.Close)
                return (res, null);
            ms.Write(buf, 0, res.Count);
            if (res.EndOfMessage)
                return (res, Encoding.UTF8.GetString(ms.ToArray()));
        }
    }

    public static async Task SendEncryptedClipboardAsync(
        WebSocket ws,
        SyncWireCrypto.SyncWireSessionCrypto crypto,
        string content,
        string? clipboardId = null,
        string source = "windows",
        CancellationToken ct = default)
    {
        var clip = new ClipboardPayload
        {
            ClipboardId = clipboardId ?? Guid.NewGuid().ToString("D"),
            Source = source,
            Content = content
        };
        var env = new EncryptedEnvelope
        {
            Payload = crypto.EncryptString(JsonSerializer.Serialize(clip))
        };
        await SendTextAsync(ws, JsonSerializer.Serialize(env), ct);
    }

    public static async Task<HttpResponseMessage> UploadPayloadAsync(
        HttpClient http,
        SyncWireCrypto.SyncWireSessionCrypto? crypto,
        string fileName,
        byte[] plainBytes,
        string encryptionMode,
        string? declaredSizeHeader = null,
        string? transferId = null,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/upload");
        req.Headers.Add("X-File-Name", WebUtility.UrlEncode(fileName));
        if (declaredSizeHeader != null)
            req.Headers.Add("X-File-Size", declaredSizeHeader);
        if (!string.IsNullOrEmpty(encryptionMode))
            req.Headers.Add("X-Encryption-Mode", encryptionMode);
        if (!string.IsNullOrEmpty(transferId))
            req.Headers.Add("X-Transfer-Id", transferId);

        if (string.Equals(encryptionMode, "CHUNKED_AES_GCM", StringComparison.OrdinalIgnoreCase) && crypto != null)
        {
            var ms = new MemoryStream();
            await using var plainMs = new MemoryStream(plainBytes, writable: false);
            await crypto.EncryptStreamChunkedAsync(plainMs, ms, null, ct);
            ms.Position = 0;
            req.Content = new StreamContent(ms);
        }
        else
        {
            req.Content = new ByteArrayContent(plainBytes);
        }

        return await http.SendAsync(req, ct);
    }

    public static async Task<(HttpStatusCode Status, byte[] PlainBytes, string EncryptionMode)> DownloadPayloadAsync(
        HttpClient http,
        SyncWireCrypto.SyncWireSessionCrypto crypto,
        string token,
        CancellationToken ct = default)
    {
        using var resp = await http.GetAsync($"/transfer/{token}", ct);
        if (!resp.IsSuccessStatusCode)
            return (resp.StatusCode, Array.Empty<byte>(), "");

        var mode = resp.Headers.TryGetValues("X-Encryption-Mode", out var vals)
            ? vals.FirstOrDefault() ?? "NONE"
            : "NONE";

        using var outMs = new MemoryStream();
        await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
        if (string.Equals(mode, "CHUNKED_AES_GCM", StringComparison.OrdinalIgnoreCase))
        {
            await crypto.DecryptStreamChunkedAsync(netStream, outMs, null, ct);
        }
        else
        {
            await netStream.CopyToAsync(outMs, ct);
        }

        return (resp.StatusCode, outMs.ToArray(), mode);
    }

    public static async Task<WindowsHereMsg> DiscoverWindowsOverUdpAsync(
        int udpPort,
        string androidDeviceId = "android-e2e-1",
        string androidDeviceName = "PixelE2E",
        CancellationToken ct = default)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var msg = new DiscoverWindowsMsg
        {
            DeviceId = androidDeviceId,
            DeviceName = androidDeviceName,
            Port = 7777,
            Protocol = "3.0"
        };
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg));
        await udp.SendAsync(bytes, new IPEndPoint(IPAddress.Loopback, udpPort), ct);

        using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        recvCts.CancelAfter(TimeSpan.FromSeconds(2));
        var reply = await udp.ReceiveAsync(recvCts.Token);
        var res = JsonSerializer.Deserialize<WindowsHereMsg>(Encoding.UTF8.GetString(reply.Buffer), JsonOpts);
        return res ?? throw new CheckAssertionException("Null devicesync_windows_here response");
    }

    public static async Task SendUdpConnectSignalAsync(int udpPort, ConnectToAndroidMsg msg, CancellationToken ct = default)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg));
        await udp.SendAsync(bytes, new IPEndPoint(IPAddress.Loopback, udpPort), ct);
    }

    public static bool ResolveWindowsHotspotMode(string claimedNetworkMode, bool localAdapterConfirmedHotspot)
    {
        return string.Equals(claimedNetworkMode, "HOTSPOT_DIRECT", StringComparison.Ordinal)
               && localAdapterConfirmedHotspot;
    }

    public static string Sha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string StripCSharpComments(string source)
    {
        // Preserves string literals while stripping // and /* ... */ comments
        var pattern = @"(@(?:""[^""]*"")+|""(?:\\.|[^""\\])*"")|//.*?$|/\*[\s\S]*?\*/";
        return Regex.Replace(source, pattern, m => m.Groups[1].Success ? m.Groups[1].Value : " ", RegexOptions.Multiline);
    }

    public static string StripKotlinComments(string source)
    {
        var pattern = @"(""(?:\\.|[^""\\])*"")|//.*?$|/\*[\s\S]*?\*/";
        return Regex.Replace(source, pattern, m => m.Groups[1].Success ? m.Groups[1].Value : " ", RegexOptions.Multiline);
    }

    public static IReadOnlyList<string> GetSourceFiles(RepoVerificationContext ctx, string relativeDir, string extension)
    {
        var fullDir = ctx.ResolvePath(relativeDir);
        if (!Directory.Exists(fullDir))
            return Array.Empty<string>();

        return Directory.GetFiles(fullDir, $"*{extension}", SearchOption.AllDirectories)
            .Where(p =>
            {
                var norm = p.Replace('/', '\\');
                return !norm.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
                       && !norm.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase)
                       && !norm.Contains("\\build\\", StringComparison.OrdinalIgnoreCase)
                       && !norm.Contains("\\.gradle\\", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
    }

    public static string ReadCombinedSource(RepoVerificationContext ctx, string relativeDir, string extension, bool stripComments = true)
    {
        var sb = new StringBuilder();
        foreach (var file in GetSourceFiles(ctx, relativeDir, extension))
        {
            var text = File.ReadAllText(file, Encoding.UTF8);
            if (stripComments)
            {
                text = extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                    ? StripCSharpComments(text)
                    : extension.Equals(".kt", StringComparison.OrdinalIgnoreCase)
                        ? StripKotlinComments(text)
                        : text;
            }
            sb.AppendLine($"// FILE: {file}");
            sb.AppendLine(text);
        }
        return sb.ToString();
    }

    public static void AssertWindowsUnitTestsPassAndCover(
        RepoVerificationContext ctx,
        DotnetTestSummary summary,
        string requirementName,
        params string[] anyRequiredTestTerms)
    {
        CheckRunner.AssertTrue(summary.ProjectExists,
            $"WindowsAgent.Tests project missing (required for {requirementName}).");
        CheckRunner.AssertTrue(summary.Command != null && summary.Command.Succeeded,
            $"dotnet test failed for {requirementName}: {summary.Command?.StdErr}");
        CheckRunner.AssertTrue(summary.Passed >= 1 && summary.Failed == 0,
            $"Expected passing Windows tests for {requirementName} (Passed={summary.Passed}, Failed={summary.Failed}).");

        var testFiles = GetSourceFiles(ctx, @"windows\WindowsAgent.Tests", ".cs");
        var matchingFiles = testFiles.Where(f =>
        {
            var body = StripCSharpComments(File.ReadAllText(f, Encoding.UTF8));
            return anyRequiredTestTerms.Any(term => body.Contains(term, StringComparison.OrdinalIgnoreCase));
        }).ToList();

        var reportedText = string.Join("\n", summary.PassedOrReportedSummaryLines);
        bool coveredInReport = anyRequiredTestTerms.Any(term =>
            reportedText.Contains(term, StringComparison.OrdinalIgnoreCase));

        CheckRunner.AssertTrue(matchingFiles.Count > 0 || coveredInReport,
            $"WindowsAgent.Tests passed ({summary.Passed} tests) but lacks coverage matching [{string.Join(", ", anyRequiredTestTerms)}] for {requirementName}.");
    }

    public static void AssertAndroidUnitTestsPassAndCover(
        RepoVerificationContext ctx,
        AndroidGradleResult gradle,
        string requirementName,
        params string[] anyRequiredTestTerms)
    {
        CheckRunner.AssertTrue(gradle.Command != null && gradle.Command.Succeeded,
            $"Gradle assembleDebug/testDebugUnitTest failed for {requirementName}: {gradle.Command?.StdErr}");
        CheckRunner.AssertTrue(gradle.TotalTests >= 1 && gradle.Failures == 0 && gradle.Errors == 0,
            $"Android unit tests failed or empty (Total={gradle.TotalTests}, Failures={gradle.Failures}, Errors={gradle.Errors}).");

        var testFiles = GetSourceFiles(ctx, @"android\app\src\test", ".kt");
        var matchedClassNames = new List<string>();
        foreach (var file in testFiles)
        {
            var body = StripKotlinComments(File.ReadAllText(file, Encoding.UTF8));
            if (anyRequiredTestTerms.Any(term => body.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (Match m in Regex.Matches(body, @"\bclass\s+([A-Za-z0-9_]+)"))
                    matchedClassNames.Add(m.Groups[1].Value);
                matchedClassNames.Add(Path.GetFileNameWithoutExtension(file));
            }
        }

        bool classExecutedAndPassed = matchedClassNames.Count > 0 && gradle.TestCases.Any(tc =>
            !tc.Failed && !tc.Skipped &&
            matchedClassNames.Any(cls =>
                tc.ClassName.Equals(cls, StringComparison.OrdinalIgnoreCase) ||
                tc.ClassName.EndsWith("." + cls, StringComparison.OrdinalIgnoreCase)));

        bool methodMatchedInJunit = gradle.TestCases.Any(tc =>
            !tc.Failed && !tc.Skipped &&
            anyRequiredTestTerms.Any(term =>
                tc.ClassName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                tc.Name.Contains(term, StringComparison.OrdinalIgnoreCase)));

        CheckRunner.AssertTrue(classExecutedAndPassed || methodMatchedInJunit,
            $"Android unit tests lack passing JUnit test case matching [{string.Join(", ", anyRequiredTestTerms)}] for {requirementName}.");
    }

    private static readonly SemaphoreSlim LintLock = new(1, 1);
    private static CommandResult? _cachedLintResult;

    public static async Task<CommandResult> RunAndroidLintAsync(
        RepoVerificationContext ctx,
        bool offline,
        CancellationToken ct)
    {
        await LintLock.WaitAsync(ct);
        try
        {
            if (_cachedLintResult != null)
                return _cachedLintResult;

            var androidDir = ctx.ResolvePath("android");
            var gradlew = Path.Combine(androidDir, "gradlew.bat");
            var offlineFlag = offline ? " --offline" : "";
            _cachedLintResult = await RepoVerificationContext.RunProcessAsync(
                "cmd.exe",
                $"/c \"\"{gradlew}\" lintDebug --no-daemon -Pkotlin.compiler.execution.strategy=in-process{offlineFlag}\"",
                androidDir,
                timeout: TimeSpan.FromMinutes(10),
                ct: ct);
            return _cachedLintResult;
        }
        finally
        {
            LintLock.Release();
        }
    }

    public static string? FindExpansionPlanPath(RepoVerificationContext ctx)
    {
        var rootPlan = ctx.ResolvePath("EXPANSION_PLAN.md");
        if (File.Exists(rootPlan)) return rootPlan;

        var docsDir = ctx.ResolvePath("docs");
        if (Directory.Exists(docsDir))
        {
            var match = Directory.GetFiles(docsDir, "*EXPANSION*PLAN*.md", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (match != null) return match;
        }
        return null;
    }

    public static async Task<(string TargetPath, string Arguments)> CreateAndInspectTempLnkAsync(
        string tempDir,
        string lnkFileName,
        string targetPath,
        string arguments,
        CancellationToken ct)
    {
        Directory.CreateDirectory(tempDir);
        var lnkPath = Path.Combine(tempDir, lnkFileName);
        var escLnk = lnkPath.Replace("'", "''");
        var escTarget = targetPath.Replace("'", "''");
        var escArgs = arguments.Replace("'", "''");

        var cmd = $"$w = New-Object -ComObject WScript.Shell; " +
                  $"$s = $w.CreateShortcut('{escLnk}'); " +
                  $"$s.TargetPath = '{escTarget}'; " +
                  $"$s.Arguments = '{escArgs}'; " +
                  $"$s.Save(); " +
                  $"$r = $w.CreateShortcut('{escLnk}'); " +
                  $"Write-Output ($r.TargetPath + '|' + $r.Arguments)";

        var res = await RepoVerificationContext.RunProcessAsync(
            "powershell",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{cmd}\"",
            tempDir,
            timeout: TimeSpan.FromSeconds(15),
            ct: ct);

        CheckRunner.AssertTrue(res.Succeeded && File.Exists(lnkPath),
            $"Failed to create/read temp .lnk shortcut: {res.StdErr}");

        var parts = res.StdOut.Trim().Split('|', 2);
        return parts.Length == 2 ? (parts[0].Trim(), parts[1].Trim()) : (res.StdOut.Trim(), "");
    }
}
