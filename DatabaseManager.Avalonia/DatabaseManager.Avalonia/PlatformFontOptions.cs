using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;
using SkiaSharp;

namespace DatabaseManager.Avalonia;

internal static class PlatformFontOptions
{
    internal static FontManagerOptions CreateForLinux()
    {
        // Fontconfig can return an alias (or a face Skia cannot render) for a
        // missing family. Use a verified, installed family rather than the alias.
        var installed = SKFontManager.Default.FontFamilies.ToArray();
        var ui = FindUsable(new[] { "Noto Sans CJK SC", "Inter", "DejaVu Sans", "Liberation Sans", "Noto Sans" }.Concat(installed));
        var mono = FindUsable(["DejaVu Sans Mono", "Liberation Mono", "Noto Sans Mono", "Ubuntu Mono", "Nimbus Mono PS"]) ?? ui;
        var mappings = new Dictionary<string, FontFamily>(StringComparer.OrdinalIgnoreCase);
        if (mono is not null)
        {
            var fallback = new FontFamily(mono);
            foreach (var name in new[] { "Consolas", "Menlo", "Cascadia Mono", "Courier New", "monospace" })
                if (FindUsable([name]) is null)
                    mappings.Add(name, fallback);
        }
        if (ui is not null)
        {
            var fallback = new FontFamily(ui);
            foreach (var name in new[] { "Inter", "Segoe UI", "Microsoft YaHei", "Microsoft YaHei UI", "sans-serif" })
                if (FindUsable([name]) is null)
                    mappings.Add(name, fallback);
        }

        return new FontManagerOptions { DefaultFamilyName = ui, FontFamilyMappings = mappings };

        string? FindUsable(IEnumerable<string> candidates)
        {
            foreach (var name in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!installed.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;
                using var typeface = SKTypeface.FromFamilyName(name);
                if (typeface is null || !string.Equals(typeface.FamilyName, name, StringComparison.OrdinalIgnoreCase))
                    continue;
                using var font = new SKFont(typeface);
                if (font.GetGlyph('A') != 0 && font.GetGlyph('0') != 0)
                    return name;
            }
            return null;
        }
    }
}
