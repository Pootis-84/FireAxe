using System;

namespace FireAxe;

/// <summary>
/// The descriptive fields of a game the user described himself or changed, persisted in the
/// settings file and applied to <see cref="SourceGame"/> on startup.
/// </summary>
public class CustomGameSave
{
    public string Id { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public uint AppId { get; set; } = 0;

    /// <summary>Folder inside the install directory, e.g. <c>hl2</c> or <c>tf</c>.</summary>
    public string GameDirectoryName { get; set; } = "";

    public string ExecutableName { get; set; } = "hl2.exe";
}
