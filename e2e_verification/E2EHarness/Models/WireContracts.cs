using System.Text.Json.Serialization;

namespace E2EHarness.Models;

public sealed class KeyExchangeC2S
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "key_exchange";

    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; set; } = "3.0";

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = "";

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = "";

    [JsonPropertyName("pubKey")]
    public string PubKey { get; set; } = "";

    [JsonPropertyName("identityPubKey")]
    public string IdentityPubKey { get; set; } = "";

    [JsonPropertyName("clientNonce")]
    public string ClientNonce { get; set; } = "";

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = "";
}

public sealed class KeyExchangeS2C
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "key_exchange";

    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; set; } = "3.0";

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = "";

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = "";

    [JsonPropertyName("pubKey")]
    public string PubKey { get; set; } = "";

    [JsonPropertyName("identityPubKey")]
    public string IdentityPubKey { get; set; } = "";

    [JsonPropertyName("serverNonce")]
    public string ServerNonce { get; set; } = "";

    [JsonPropertyName("networkMode")]
    public string NetworkMode { get; set; } = "SHARED_WIFI_LAN";

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = "";

    [JsonPropertyName("sessionToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionToken { get; set; }
}

public sealed class EncryptedEnvelope
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "encrypted";

    [JsonPropertyName("payload")]
    public string Payload { get; set; } = "";
}

public sealed class SessionInitPayload
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "session_init";

    [JsonPropertyName("sessionToken")]
    public string SessionToken { get; set; } = "";

    [JsonPropertyName("networkMode")]
    public string NetworkMode { get; set; } = "SHARED_WIFI_LAN";
}

public sealed class ClipboardPayload
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "clipboard";

    [JsonPropertyName("clipboardId")]
    public string ClipboardId { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";
}

public sealed class TransferInfoDto
{
    [JsonPropertyName("token")]
    public string Token { get; set; } = "";

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = "";

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("mimeType")]
    public string MimeType { get; set; } = "application/octet-stream";
}

public sealed class FilesAvailablePayload
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "files_available";

    [JsonPropertyName("files")]
    public List<TransferInfoDto> Files { get; set; } = new();
}

public sealed class HelloResponse
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = "ok";

    [JsonPropertyName("device")]
    public string Device { get; set; } = "";

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = "";

    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "3.0";

    [JsonPropertyName("networkMode")]
    public string NetworkMode { get; set; } = "SHARED_WIFI_LAN";

    [JsonPropertyName("features")]
    public List<string> Features { get; set; } = new();
}

public sealed class DiscoverWindowsMsg
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "devicesync_discover_windows";

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = "";

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = "";

    [JsonPropertyName("port")]
    public int Port { get; set; } = 7777;

    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "3.0";
}

public sealed class WindowsHereMsg
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "devicesync_windows_here";

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = "";

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = "";

    [JsonPropertyName("port")]
    public int Port { get; set; } = 7778;

    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "3.0";
}

public sealed class ConnectToAndroidMsg
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "devicesync_connect_to_android";

    [JsonPropertyName("targetDeviceId")]
    public string TargetDeviceId { get; set; } = "";

    [JsonPropertyName("androidDeviceId")]
    public string AndroidDeviceId { get; set; } = "";

    [JsonPropertyName("androidDeviceName")]
    public string AndroidDeviceName { get; set; } = "";

    [JsonPropertyName("androidPort")]
    public int AndroidPort { get; set; } = 7777;

    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "3.0";
}

public sealed class TrustedDeviceDto
{
    [JsonPropertyName("DeviceId")]
    public string DeviceId { get; set; } = "";

    [JsonPropertyName("DeviceName")]
    public string DeviceName { get; set; } = "";

    [JsonPropertyName("IdentityPubKey")]
    public string IdentityPubKey { get; set; } = "";

    [JsonPropertyName("LastKnownIp")]
    public string? LastKnownIp { get; set; }

    [JsonPropertyName("ApprovedAt")]
    public string? ApprovedAt { get; set; }
}

public sealed class WindowsSettingsDto
{
    [JsonPropertyName("DeviceDisplayName")]
    public string DeviceDisplayName { get; set; } = "";

    [JsonPropertyName("DownloadFolder")]
    public string DownloadFolder { get; set; } = "";

    [JsonPropertyName("AutoConnectEnabled")]
    public bool AutoConnectEnabled { get; set; } = true;

    [JsonPropertyName("WifiDiscoveryEnabled")]
    public bool WifiDiscoveryEnabled { get; set; } = true;

    [JsonPropertyName("SendToEnabled")]
    public bool SendToEnabled { get; set; }

    [JsonPropertyName("ContextMenuEnabled")]
    public bool ContextMenuEnabled { get; set; }

    [JsonPropertyName("TrustedDevices")]
    public List<TrustedDeviceDto> TrustedDevices { get; set; } = new();
}
