using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Dalamud.Configuration;
using Dalamud.Game.Chat;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace MacroPinNote;

// Pins multi-line chat macros into tabs in a small note window.
// Read-only: never sends chat, never requests anything from the
// server. Map flags found in chat are kept for one-click map
// display; clicking a flag opens the map and inserts <flag>
// into the chat input (sending stays manual).
public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/mpn";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;
    [PluginService] internal static IContextMenu ContextMenu { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    internal Configuration Config { get; }
    private readonly WindowSystem _windows = new("MacroPinNote");
    private readonly MainWindow _window;

    // Recent chat lines kept for block detection (not persisted).
    internal readonly List<ChatLine> Recent = new();

    internal sealed class ChatLine
    {
        public XivChatType Kind;
        public string Sender = "";
        public string Text = "";
        public DateTime At;
    }

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        SanitizeConfig();
        _window = new MainWindow(this);
        _windows.AddWindow(_window);
        CommandManager.AddHandler(CommandName, new Dalamud.Game.Command.CommandInfo((_, _) => _window.Toggle())
        {
            HelpMessage = "Open MacroPin Note.",
        });
        Chat.ChatMessage += OnChatMessage;
        ContextMenu.OnMenuOpened += OnMenuOpened;
        PluginInterface.UiBuilder.Draw += _windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi += _window.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += _window.Toggle;
    }

    // A hand-edited or old config must not crash Draw every
    // frame: drop null entries, fill null strings/lists, clamp
    // values, and give every pin a stable unique id.
    private void SanitizeConfig()
    {
        Config.Pins ??= new();
        Config.Flags ??= new();
        Config.Pins.RemoveAll(pin => pin == null);
        if (Config.Pins.Count > 100)
            Config.Pins.RemoveRange(0, Config.Pins.Count - 100);
        var ids = new HashSet<string>();
        foreach (var pin in Config.Pins)
        {
            pin.Title ??= "";
            pin.Lines ??= new();
            pin.Lines.RemoveAll(line => line == null);
            if (pin.Lines.Count > 300)
                pin.Lines.RemoveRange(300, pin.Lines.Count - 300);
            if (string.IsNullOrEmpty(pin.Id) || !ids.Add(pin.Id))
            {
                pin.Id = Guid.NewGuid().ToString("N");
                ids.Add(pin.Id);
            }
        }
        Config.Flags.RemoveAll(flag => flag == null);
        if (Config.Flags.Count > 20)
            Config.Flags.RemoveRange(0, Config.Flags.Count - 20);
        foreach (var flag in Config.Flags)
        {
            flag.Label ??= "";
            flag.Sender ??= "";
            flag.Channel ??= "";
        }
        if (!JobMark.Roles.Contains(Config.MyRole))
            Config.MyRole = "";
        if (!float.IsFinite(Config.Alpha))
            Config.Alpha = 0.85f;
        Config.Alpha = Math.Clamp(Config.Alpha, 0.2f, 1f);
    }

    public void Dispose()
    {
        Chat.ChatMessage -= OnChatMessage;
        ContextMenu.OnMenuOpened -= OnMenuOpened;
        PluginInterface.UiBuilder.Draw -= _windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= _window.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= _window.Toggle;
        CommandManager.RemoveHandler(CommandName);
        _windows.RemoveAllWindows();
    }

    private void OnChatMessage(IHandleableChatMessage message)
    {
        try
        {
            var kind = message.LogKind;
            // Keep map flags from any channel.
            foreach (var payload in message.Message.Payloads)
            {
                if (payload is MapLinkPayload map)
                    AddFlag(map, StripSender(message.Sender.TextValue), message.LogKind);
            }
            // Party/alliance per spec; Echo kept so the user can
            // test solo and pin their own notes.
            if (kind is not (XivChatType.Party or XivChatType.Alliance
                or XivChatType.CrossParty or XivChatType.Echo))
                return;
            var line = new ChatLine
            {
                Kind = kind,
                Sender = message.Sender.TextValue,
                Text = message.Message.TextValue,
                At = DateTime.Now,
            };
            Recent.Add(line);
            while (Recent.Count > 300) Recent.RemoveAt(0);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "chat handling failed");
        }
    }

    private void AddFlag(MapLinkPayload map, string sender, XivChatType kind)
    {
        var flag = new FlagEntry
        {
            TerritoryId = map.TerritoryType.RowId,
            MapId = map.Map.RowId,
            RawX = map.RawX,
            RawY = map.RawY,
            Label = $"{map.PlaceName} {map.CoordinateString}",
            Sender = sender,
            At = DateTime.Now,
            Channel = kind switch
            {
                XivChatType.Party or XivChatType.CrossParty => "PT",
                XivChatType.Alliance => "アライアンス",
                XivChatType.Say => "Say",
                XivChatType.Yell => "Yell",
                XivChatType.Shout => "Shout",
                XivChatType.Echo => "Echo",
                XivChatType.FreeCompany => "FC",
                XivChatType.TellIncoming or XivChatType.TellOutgoing => "Tell",
                _ => kind.ToString(),
            },
        };
        var existing = Config.Flags.FirstOrDefault(f =>
            f.TerritoryId == flag.TerritoryId
            && f.RawX == flag.RawX && f.RawY == flag.RawY);
        if (existing != null)
        {
            // Repeated identical flags (chat spam) must not
            // rewrite the config file every message.
            if (existing.Sender == flag.Sender
                && (flag.At - existing.At).TotalMinutes < 2)
                return;
            existing.Sender = flag.Sender;
            existing.At = flag.At;
            existing.Channel = flag.Channel;
            Config.Flags.Remove(existing);
            Config.Flags.Add(existing);
            Config.Save();
            return;
        }
        Config.Flags.Add(flag);
        while (Config.Flags.Count > 20) Config.Flags.RemoveAt(0);
        Config.Save();
    }

    internal static string StripSender(string sender)
    {
        // Sender may carry a leading icon glyph and @World suffix.
        var s = sender.Trim();
        var at = s.IndexOf('@');
        if (at > 0) s = s[..at];
        int i = 0;
        while (i < s.Length && !char.IsLetter(s[i])) i++;
        return s[i..].Trim();
    }

    // Block ending at a line: same channel + same sender, lines
    // within maxGap seconds of each other, other senders in
    // between ignored.
    private List<ChatLine> BlockEndingAt(int end, double maxGap = 10)
    {
        var last = Recent[end];
        var block = new List<ChatLine> { last };
        var cursor = last.At;
        for (int i = end - 1; i >= 0 && block.Count < 30; i--)
        {
            var line = Recent[i];
            if (line.Kind != last.Kind || line.Sender != last.Sender)
                continue;
            if ((cursor - line.At).TotalSeconds > maxGap) break;
            block.Add(line);
            cursor = line.At;
        }
        block.Reverse();
        return block;
    }

    private static readonly Regex MacroLike = new(
        @"(?<![A-Za-z0-9])(MT|ST|H1|H2|D1|D2|D3|D4)(?![A-Za-z0-9])|【|■|□",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Latest multi-line block. Chatter after the macro (position
    // declarations, "ok", ...) must not steal the pin, so a
    // macro-looking block wins over a merely recent one, and a
    // fast burst (macro paste) wins over slow chatter.
    internal List<ChatLine> LatestBlock() => PickBlock(null);

    // Latest block from one sender, for chat right-click where
    // the clicked name is known.
    internal List<ChatLine> LatestBlockBySender(string senderName)
        => PickBlock(senderName);

    private List<ChatLine> PickBlock(string? senderName)
    {
        // Pressing pin long after the macro flowed must not
        // resurrect an old block as if it were the latest.
        var cutoff = DateTime.Now.AddMinutes(-30);
        bool Fresh(ChatLine line) => line.At >= cutoff;

        bool FromSender(ChatLine line) => senderName == null
            || string.Equals(StripSender(line.Sender), senderName,
                StringComparison.OrdinalIgnoreCase);

        for (int i = Recent.Count - 1; i >= 0; i--)
        {
            if (!Fresh(Recent[i])) break;
            if (!FromSender(Recent[i])) continue;
            var block = BlockEndingAt(i);
            if (block.Count >= 2
                && block.Any(l => MacroLike.IsMatch(l.Text)))
                return block;
        }
        foreach (var gap in new[] { 3.0, 10.0 })
        {
            for (int i = Recent.Count - 1; i >= 0; i--)
            {
                if (!Fresh(Recent[i])) break;
                if (!FromSender(Recent[i])) continue;
                var block = BlockEndingAt(i, gap);
                if (block.Count >= 2) return block;
            }
        }
        for (int i = Recent.Count - 1; i >= 0; i--)
        {
            if (!Fresh(Recent[i])) break;
            if (FromSender(Recent[i]))
                return BlockEndingAt(i);
        }
        return new();
    }

    internal void PinBlock(List<ChatLine> block)
    {
        if (block.Count == 0) return;
        var title = block[0].Text.Trim();
        if (title.Length > 24)
        {
            title = title[..24];
            if (char.IsHighSurrogate(title[^1]))
                title = title[..^1];
        }
        if (title.Length == 0) title = "macro";
        // Unbounded tabs would make the tab bar and every
        // config save heavier forever; drop the oldest.
        while (Config.Pins.Count >= 100)
            Config.Pins.RemoveAt(0);
        Config.Pins.Add(new PinEntry
        {
            Title = title,
            Lines = block.Select(l => l.Text).ToList(),
        });
        Config.Save();
        _window.IsOpen = true;
        _window.SelectLastTab();
    }

    private void OnMenuOpened(IMenuOpenedArgs args)
    {
        if (args.AddonName is not ("ChatLog" or "_ChatLog"
            or "_ChatLogPanel_0" or "_ChatLogPanel_1"
            or "_ChatLogPanel_2" or "_ChatLogPanel_3"
            or "ChatLogPanel_0" or "ChatLogPanel_1"
            or "ChatLogPanel_2" or "ChatLogPanel_3"))
            return;
        // TargetName may carry a glyph / @World suffix, same
        // as chat senders; compare in stripped form.
        var rawTarget = (args.Target as MenuTargetDefault)?.TargetName;
        var targetName = string.IsNullOrEmpty(rawTarget)
            ? null : StripSender(rawTarget);
        args.AddMenuItem(new MenuItem
        {
            PrefixChar = 'M',
            Name = string.IsNullOrEmpty(targetName)
                ? "MacroPin: 直近の塊を固定"
                : "MacroPin: この人の直近の塊を固定",
            OnClicked = _ => PinBlock(string.IsNullOrEmpty(targetName)
                ? LatestBlock()
                : LatestBlockBySender(targetName)),
        });
    }
}

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public List<PinEntry> Pins { get; set; } = new();
    public List<FlagEntry> Flags { get; set; } = new();
    public string MyRole { get; set; } = "";
    public float Alpha { get; set; } = 0.85f;
    public void Save()
    {
        // A failed write (disk full, locked file) must not
        // crash the draw loop from a click handler.
        try
        {
            Plugin.PluginInterface.SavePluginConfig(this);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "config save failed");
        }
    }
}

public sealed class PinEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public List<string> Lines { get; set; } = new();
}

public sealed class FlagEntry
{
    public uint TerritoryId { get; set; }
    public uint MapId { get; set; }
    public int RawX { get; set; }
    public int RawY { get; set; }
    public string Label { get; set; } = "";
    public string Sender { get; set; } = "";
    public DateTime At { get; set; }
    public string Channel { get; set; } = "";
}

internal static class JobMark
{
    internal static readonly string[] Roles =
        { "MT", "ST", "H1", "H2", "D1", "D2", "D3", "D4" };
}
