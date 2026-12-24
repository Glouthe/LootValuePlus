using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LootValuePlus;

internal sealed class SummaryHotkey
{
	internal static readonly string[] Modes = ["Always visible", "Toggle", "Hold"];
	private static readonly (int Code, string Label)[] Keys = BuildKeys();
	internal static IReadOnlyList<(int Code, string Label)> Options => Keys;

	private bool toggled;
	private bool ready;
	private int lastKey;
	private SummaryVisibilityMode lastMode;

	private static (int Code, string Label)[] BuildKeys()
	{
		var keys = new List<(int, string)>
		{
			(0, "Select a key"), (0x04, "Middle mouse"), (0x05, "Mouse 4"), (0x06, "Mouse 5"),
			(0x01, "Left mouse"), (0x02, "Right mouse")
		};
		for (int i = 0; i < 24; i++) keys.Add((0x70 + i, $"F{i + 1}"));
		for (int i = 'A'; i <= 'Z'; i++) keys.Add((i, ((char)i).ToString()));
		for (int i = '0'; i <= '9'; i++) keys.Add((i, ((char)i).ToString()));
		for (int i = 0; i < 10; i++) keys.Add((0x60 + i, $"Numpad {i}"));
		keys.AddRange([
			(0x6A, "Numpad *"), (0x6B, "Numpad +"), (0x6D, "Numpad -"),
			(0x6E, "Numpad ."), (0x6F, "Numpad /"), (0x90, "Num Lock"),
			(0x10, "Shift"), (0xA0, "Left Shift"), (0xA1, "Right Shift"),
			(0x11, "Ctrl"), (0xA2, "Left Ctrl"), (0xA3, "Right Ctrl"),
			(0x12, "Alt"), (0xA4, "Left Alt"), (0xA5, "Right Alt"),
			(0x09, "Tab"), (0x20, "Space"), (0x08, "Backspace"), (0x0D, "Enter"),
			(0x14, "Caps Lock"), (0x1B, "Escape"), (0x13, "Pause"), (0x91, "Scroll Lock"),
			(0x2D, "Insert"), (0x2E, "Delete"), (0x24, "Home"), (0x23, "End"),
			(0x21, "Page Up"), (0x22, "Page Down"), (0x25, "Left arrow"), (0x26, "Up arrow"),
			(0x27, "Right arrow"), (0x28, "Down arrow"), (0xC0, "Backtick"), (0xBD, "Minus"),
			(0xBB, "Equals"), (0xDB, "Left bracket"), (0xDD, "Right bracket"),
			(0xDC, "Backslash"), (0xBA, "Semicolon"), (0xDE, "Quote"), (0xBC, "Comma"),
			(0xBE, "Period"), (0xBF, "Slash"), (0xE2, "OEM 102")
		]);
		return keys.ToArray();
	}

	internal static string KeyName(int code)
	{
		foreach (var key in Keys)
			if (key.Code == code) return key.Label;
		return Keys[0].Label;
	}

	[DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int virtualKey);

	internal bool IsVisible(ValueSummarySettings settings, bool allowInput)
	{
		bool down = allowInput && settings.Enabled && settings.VisibilityMode != SummaryVisibilityMode.Always
			&& settings.VisibilityKey is > 0 and <= 0xFE && (GetAsyncKeyState(settings.VisibilityKey) & 0x8000) != 0;
		return Update(settings, allowInput, down);
	}

	internal bool Update(ValueSummarySettings settings, bool allowInput, bool down)
	{
		if (settings.VisibilityMode != lastMode || settings.VisibilityKey != lastKey || !settings.Enabled)
		{
			Reset();
			lastKey = settings.VisibilityKey;
			lastMode = settings.VisibilityMode;
		}
		if (!settings.Enabled) return false;
		if (lastMode == SummaryVisibilityMode.Always) return true;
		if (lastKey is <= 0 or > 0xFE) return false;

		// A key held while typing, changing the binding or returning to the game
		// must be released before it can toggle the panel.
		if (!allowInput) Suspend();
		else if (!down) ready = true;
		else if (ready && lastMode == SummaryVisibilityMode.Toggle)
		{
			toggled = !toggled;
			ready = false;
		}
		return lastMode == SummaryVisibilityMode.Hold ? ready && down : toggled;
	}

	internal void Suspend() => ready = false;

	internal void Reset()
	{
		ready = false;
		toggled = false;
	}
}
