namespace ZedPhoneShot.Core.Connection;

public enum ConnectionNoticeKind { Connected, Lost, Reconnected, ActionNeeded }

public sealed record ConnectionNotice(ConnectionNoticeKind Kind, string Message);

/// <summary>A device adb currently lists, identified independently of how it is connected.</summary>
public sealed record AvailableDevice(string Id, string Model, string Serial);
