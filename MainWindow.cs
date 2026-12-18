using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.RegularExpressions;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace MacroPinNote;

public sealed class MainWindow : Window
{
    private readonly Plugin _plugin;
    private int _selectedTab;
    private bool _selectLast;
    private bool _selecting;
    private int _rangeStart = -1;
    private int _rangeEnd = -1;
    // Snapshot taken when selection opens: Recent shifts as
    // new chat arrives (300-line cap), which would silently
    // move the selected indices to different lines.
    private List<Plugin.ChatLine>? _selectSnapshot;
    private bool _confirmClearFlags;

    private static readonly Regex RoleToken = new(
        @"(?<![A-Za-z0-9])(MT|ST|H1|H2|D1|D2|D3|D4)(?![A-Za-z0-9])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public MainWindow(Plugin plugin)
        : base("MacroPin Note##mpn")
    {
        _plugin = plugin;
        Size = new Vector2(460, 380);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(320, 220),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    internal void SelectLastTab() => _selectLast = true;

    public override void OnClose()
    {
        // Reopening must not show a stale selection snapshot
        // or an armed delete confirmation.
        _selecting = false;
        _selectSnapshot = null;
        _rangeStart = _rangeEnd = -1;
        _confirmClearFlags = false;
    }

    public override void PreDraw()
    {
        // Must run before the window begins; inside Draw it is
        // already too late for this frame's background.
        ImGui.SetNextWindowBgAlpha(_plugin.Config.Alpha);
    }

    public override void Draw()
    {
        var cfg = _plugin.Config;

        DrawRoleBar(cfg);
        float alpha = cfg.Alpha;
        ImGui.SetNextItemWidth(120);
        if (ImGui.SliderFloat("透明度", ref alpha, 0.2f, 1f, "%.2f"))
            cfg.Alpha = alpha;
        if (ImGui.IsItemDeactivatedAfterEdit())
            cfg.Save();
        ImGui.Separator();

        if (ImGui.Button("直近の塊を固定"))
            _plugin.PinBlock(_plugin.LatestBlock());
        ImGui.SameLine();
        if (ImGui.Button(_selecting ? "選択をやめる" : "選択した範囲を固定"))
        {
            _selecting = !_selecting;
            _rangeStart = _rangeEnd = -1;
            _selectSnapshot = _selecting
                ? new List<Plugin.ChatLine>(_plugin.Recent) : null;
        }
        ImGui.SameLine();
        ImGui.TextDisabled($"直近{_plugin.Recent.Count}行を保持中");

        if (_selecting) DrawRangeSelect();
        else DrawPins(cfg);
    }

    private void DrawRoleBar(Configuration cfg)
    {
        ImGui.Text("担当");
        foreach (var role in JobMark.Roles)
        {
            ImGui.SameLine();
            bool mine = cfg.MyRole == role;
            if (mine)
                ImGui.PushStyleColor(ImGuiCol.Button,
                    new Vector4(0.75f, 0.55f, 0.10f, 1f));
            if (ImGui.SmallButton(role))
            {
                cfg.MyRole = mine ? "" : role;
                cfg.Save();
            }
            if (mine) ImGui.PopStyleColor();
        }
    }

    private void DrawPins(Configuration cfg)
    {
        if (_selectLast)
            _selectedTab = cfg.Pins.Count - 1;
        if (!ImGui.BeginTabBar("pins")) return;
        // Flag tab is fixed at the left end.
        if (ImGui.BeginTabItem("フラグ##flags"))
        {
            DrawFlags(cfg);
            ImGui.EndTabItem();
        }

        int remove = -1;
        for (int i = 0; i < cfg.Pins.Count; i++)
        {
            var pin = cfg.Pins[i];
            bool open = true;
            // SetSelected only on the frame a new pin arrives;
            // applying it every frame would fight tab clicks.
            var flags = _selectLast && i == _selectedTab
                ? ImGuiTabItemFlags.SetSelected
                : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem($"{pin.Title.Replace("#", "＃")}##pin{pin.Id}", ref open, flags))
            {
                _selectedTab = i;
                string title = pin.Title;
                ImGui.SetNextItemWidth(220);
                ImGui.PushStyleColor(ImGuiCol.Text,
                    new Vector4(0.45f, 0.85f, 1f, 1f));
                ImGui.PushStyleColor(ImGuiCol.FrameBg,
                    new Vector4(0.10f, 0.22f, 0.35f, 0.9f));
                if (ImGui.InputText($"タブ名##title{pin.Id}", ref title, 128))
                    pin.Title = title;
                ImGui.PopStyleColor(2);
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    if (string.IsNullOrWhiteSpace(pin.Title))
                        pin.Title = "macro";
                    cfg.Save();
                }
                ImGui.SameLine();
                ImGui.PushStyleColor(ImGuiCol.Button,
                    new Vector4(0.75f, 0.55f, 0.10f, 1f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered,
                    new Vector4(0.90f, 0.68f, 0.15f, 1f));
                ImGui.PushStyleColor(ImGuiCol.Text,
                    new Vector4(0.05f, 0.05f, 0.05f, 1f));
                if (ImGui.SmallButton($"本文をコピー##copy{pin.Id}"))
                    ImGui.SetClipboardText(string.Join("\n", pin.Lines));
                ImGui.PopStyleColor(3);
                // Long macro lines scroll sideways instead of
                // wrapping, so the macro layout stays intact.
                float height = Math.Max(60f,
                    ImGui.GetContentRegionAvail().Y);
                if (ImGui.BeginChild($"pinlines{pin.Id}",
                        new Vector2(0, height), false,
                        ImGuiWindowFlags.HorizontalScrollbar))
                {
                    foreach (var line in pin.Lines)
                        DrawMacroLine(cfg, line);
                }
                ImGui.EndChild();
                ImGui.EndTabItem();
            }
            if (!open) remove = i;
        }
        ImGui.EndTabBar();
        _selectLast = false;
        if (remove >= 0)
        {
            cfg.Pins.RemoveAt(remove);
            _selectedTab = Math.Max(0, Math.Min(_selectedTab, cfg.Pins.Count - 1));
            cfg.Save();
        }
    }

    // Draw one macro line, highlighting lines that mention the
    // user's own manually chosen position.
    private void DrawMacroLine(Configuration cfg, string line)
    {
        bool mine = cfg.MyRole.Length > 0 && ContainsRole(line, cfg.MyRole);
        if (!mine)
        {
            ImGui.TextUnformatted(line);
            return;
        }
        // Segment rendering: my role token gets a bright color
        // and a background box, the rest of the line stays plain.
        int pos = 0;
        bool first = true;
        foreach (Match m in RoleToken.Matches(line))
        {
            if (m.Groups[1].Value.ToUpperInvariant() != cfg.MyRole)
                continue;
            if (m.Index > pos)
            {
                if (!first) ImGui.SameLine(0, 0);
                ImGui.TextUnformatted(line[pos..m.Index]);
                first = false;
            }
            if (!first) ImGui.SameLine(0, 0);
            var tokenPos = ImGui.GetCursorScreenPos();
            var tokenSize = ImGui.CalcTextSize(m.Value);
            ImGui.GetWindowDrawList().AddRectFilled(
                tokenPos - new Vector2(2, 1),
                tokenPos + tokenSize + new Vector2(2, 1),
                ImGui.GetColorU32(new Vector4(0.75f, 0.55f, 0.10f, 0.9f)),
                3f);
            ImGui.PushStyleColor(ImGuiCol.Text,
                new Vector4(0.05f, 0.05f, 0.05f, 1f));
            ImGui.TextUnformatted(m.Value);
            ImGui.PopStyleColor();
            first = false;
            pos = m.Index + m.Length;
        }
        if (pos < line.Length)
        {
            if (!first) ImGui.SameLine(0, 0);
            ImGui.TextUnformatted(line[pos..]);
        }
        if (first)
            ImGui.TextUnformatted(line);
    }

    private static bool ContainsRole(string line, string role)
    {
        foreach (Match m in RoleToken.Matches(line))
            if (m.Groups[1].Value.ToUpperInvariant() == role) return true;
        return false;
    }

    // Pick a start line and an end line from recent chat, then
    // pin everything between them.
    private void DrawRangeSelect()
    {
        var recent = _selectSnapshot ?? _plugin.Recent;
        ImGui.TextWrapped("開始行と終了行をクリックしてください。");
        if (_rangeStart >= 0 && _rangeEnd >= 0)
        {
            if (ImGui.Button("この範囲を固定"))
            {
                int a = Math.Clamp(Math.Min(_rangeStart, _rangeEnd),
                    0, recent.Count - 1);
                int b = Math.Clamp(Math.Max(_rangeStart, _rangeEnd),
                    0, recent.Count - 1);
                _plugin.PinBlock(recent.GetRange(a, b - a + 1));
                _selecting = false;
                _selectSnapshot = null;
                _rangeStart = _rangeEnd = -1;
                return;
            }
            ImGui.SameLine();
        }
        if (ImGui.BeginChild("recent", new Vector2(0, 0), false,
                ImGuiWindowFlags.HorizontalScrollbar))
        {
            for (int i = 0; i < recent.Count; i++)
            {
                bool inRange = _rangeStart >= 0
                    && i >= Math.Min(_rangeStart, _rangeEnd < 0 ? _rangeStart : _rangeEnd)
                    && i <= Math.Max(_rangeStart, _rangeEnd < 0 ? _rangeStart : _rangeEnd);
                var line = recent[i];
                // '#' in chat text would be parsed as an ImGui
                // id separator and collide between lines.
                if (ImGui.Selectable(
                        $"{Plugin.StripSender(line.Sender)}: {line.Text}".Replace("#", "＃") + $"##r{i}",
                        inRange))
                {
                    if (_rangeStart < 0 || _rangeEnd >= 0)
                    {
                        _rangeStart = i;
                        _rangeEnd = -1;
                    }
                    else
                    {
                        _rangeEnd = i;
                    }
                }
            }
            // Keep the newest lines in view.
            if (ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 1)
                ImGui.SetScrollHereY(1f);
        }
        ImGui.EndChild();
    }

    private void DrawFlags(Configuration cfg)
    {
        if (cfg.Flags.Count == 0)
        {
            ImGui.TextWrapped("フラグはまだありません。チャットに地図リンクが流れるとここに残ります。");
            return;
        }
        int remove = -1;
        // Two-step: one stray click must not wipe all flags.
        if (_confirmClearFlags)
            ImGui.PushStyleColor(ImGuiCol.Button,
                new Vector4(0.75f, 0.20f, 0.20f, 1f));
        bool clearClicked = ImGui.SmallButton(
            _confirmClearFlags ? "本当に全削除？" : "フラグを全削除");
        if (_confirmClearFlags)
            ImGui.PopStyleColor();
        if (clearClicked)
        {
            if (!_confirmClearFlags)
            {
                _confirmClearFlags = true;
            }
            else
            {
                _confirmClearFlags = false;
                cfg.Flags.Clear();
                cfg.Save();
                return;
            }
        }
        if (ImGui.BeginChild("flags", new Vector2(0, 0), false))
        {
            for (int i = 0; i < cfg.Flags.Count; i++)
            {
                var flag = cfg.Flags[i];
                ImGui.PushID(i);
                if (ImGui.SmallButton(
                        flag.Label.Length > 0 ? flag.Label : "フラグ"))
                {
                    _confirmClearFlags = false;
                    OpenFlag(flag);
                }
                if (flag.Sender.Length > 0)
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled(flag.Channel.Length > 0
                        ? $"{flag.Channel} {flag.Sender} {flag.At:MM/dd HH:mm}"
                        : $"{flag.Sender} {flag.At:MM/dd HH:mm}");
                }
                ImGui.SameLine();
                if (ImGui.SmallButton("×")) remove = i;
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
        if (remove >= 0)
        {
            cfg.Flags.RemoveAt(remove);
            cfg.Save();
        }
    }

    private void OpenFlag(FlagEntry flag)
    {
        try
        {
            var link = new MapLinkPayload(
                flag.TerritoryId, flag.MapId, flag.RawX, flag.RawY);
            Plugin.GameGui.OpenMapWithMapLink(link);
        }
        catch (Exception ex)
        {
            // Do not insert <flag>: it would point at whatever
            // flag was on the map before, not this one.
            Plugin.Log.Warning(ex, "open map failed");
            return;
        }
        if (!InsertFlagText())
            ImGui.SetClipboardText("<flag>");
    }

    // Insert <flag> into the native chat input. Sending stays
    // manual (Enter). Returns false if the input was not found,
    // so the caller can fall back to the clipboard.
    private static unsafe bool InsertFlagText()
    {
        try
        {
            var addon = Plugin.GameGui.GetAddonByName<AddonChatLog>("ChatLog");
            if (addon == null || !addon->IsVisible
                || addon->TextInput == null)
            {
                Plugin.Log.Warning("chat input not found");
                return false;
            }
            addon->TextInput->InsertText("<flag>");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "insert <flag> failed");
            return false;
        }
    }
}
