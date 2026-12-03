using System.Text.Json;

namespace ConsoleCowboy.Core;

public enum StartAction
{
    /// <summary>A terminal tab (or whatever the connection opens in).</summary>
    Connect,
    Files,
    /// <summary>The Run command window, for a connection or every connection in a tag.</summary>
    Run,
}

/// <summary>
/// Something to open at startup: <c>--connect "core-sw-01"</c>, <c>--files "core-sw-01"</c>, <c>--run "Switches"</c>
/// (a name, host or id; repeatable). A second start hands them to the copy that is already running.
/// </summary>
public sealed record StartCommand(StartAction Action, string Target)
{
    private const int MaxReceived = 50;
    private const int MaxTargetLength = 256;

    /// <summary>Arguments that aren't one of these are ignored.</summary>
    public static IReadOnlyList<StartCommand> Parse(IReadOnlyList<string> args)
    {
        var commands = new List<StartCommand>();
        for (int i = 0; i + 1 < args.Count; i++)
        {
            StartAction? action = args[i].TrimStart('-', '/').ToLowerInvariant() switch
            {
                "connect" or "c" => StartAction.Connect,
                "files" => StartAction.Files,
                "run" => StartAction.Run,
                _ => null,
            };
            if (action is { } known) commands.Add(new StartCommand(known, args[++i]));
        }
        return commands;
    }

    /// <summary>The form another copy reads with <see cref="Unpack"/>.</summary>
    public static byte[] Pack(IEnumerable<StartCommand> commands) =>
        JsonSerializer.SerializeToUtf8Bytes(commands.SelectMany(c => new[] { "--" + c.Action.ToString().ToLowerInvariant(), c.Target }));

    /// <summary>
    /// Reads what another process sent, which could be anything: only commands the command line has, not too many, each
    /// with a target that can be a name (it is looked up among the saved connections, and shown if it isn't there).
    /// </summary>
    /// <exception cref="JsonException">It isn't a list of arguments.</exception>
    public static IReadOnlyList<StartCommand> Unpack(byte[] message)
    {
        var args = JsonSerializer.Deserialize<string?[]>(message) ?? throw new JsonException();
        return Parse(args.Select(a => a ?? "").ToArray())
            .Where(c => c.Target.Length is > 0 and <= MaxTargetLength && !c.Target.Any(char.IsControl))
            .Take(MaxReceived)
            .ToList();
    }
}
