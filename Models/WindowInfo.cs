using System;

namespace HoloBoardOverlay.Models;

public sealed class WindowInfo
{
    public IntPtr Handle { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }

    public string DisplayName
    {
        get
        {
            var shortTitle = Title.Length > 58 ? Title.Substring(0, 55) + "..." : Title;
            return string.IsNullOrEmpty(ProcessName)
                ? shortTitle
                : $"{shortTitle}  [{ProcessName}]";
        }
    }

    public override string ToString() => DisplayName;
}
