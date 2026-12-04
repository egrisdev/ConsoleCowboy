using Renci.SshNet;

namespace ConsoleCowboy.Core.Ssh;

/// <summary>What an SSH connection agreed on with its server, and what that means for the user.</summary>
public sealed class SshEncryption
{
    /// <summary>The issue a connection has when its key exchange isn't post-quantum.</summary>
    public const string NotPostQuantum = "not post-quantum";

    /// <summary>
    /// What OpenSSH no longer offers by default. Not hmac-sha1, which it does: SHA-1's collisions don't weaken it.
    /// </summary>
    private static readonly HashSet<string> OutdatedAlgorithms = new(StringComparer.Ordinal)
    {
        "diffie-hellman-group1-sha1", "diffie-hellman-group14-sha1", "diffie-hellman-group-exchange-sha1",
        "3des-cbc", "aes128-cbc", "aes192-cbc", "aes256-cbc",
        "ssh-rsa", "ssh-rsa-cert-v01@openssh.com",
    };

    public SshEncryption(string? keyExchange, string? cipher, string? hostKey)
        : this(keyExchange, cipher, cipher, hostKey) { }

    private SshEncryption(string? keyExchange, string? sent, string? received, string? hostKey)
    {
        KeyExchange = keyExchange ?? "";
        Cipher = sent == received ? sent ?? "" : $"{sent} / {received}";
        HostKey = hostKey ?? "";
        IsPostQuantum = KeyExchange.StartsWith("mlkem", StringComparison.Ordinal) || KeyExchange.StartsWith("sntrup", StringComparison.Ordinal);
        Outdated = new[] { keyExchange, sent, received, hostKey }.OfType<string>().Where(OutdatedAlgorithms.Contains).Distinct().ToList();
        Issues = (IsPostQuantum ? Outdated : Outdated.Prepend(NotPostQuantum)).ToList();
    }

    internal static SshEncryption Of(ConnectionInfo info) => new(info.CurrentKeyExchangeAlgorithm, info.CurrentClientEncryption,
        info.CurrentServerEncryption, info.CurrentHostKeyAlgorithm);

    public string KeyExchange { get; }
    public string Cipher { get; }
    public string HostKey { get; }
    public bool IsPostQuantum { get; }

    /// <summary>The algorithms in use that OpenSSH retired.</summary>
    public IReadOnlyList<string> Outdated { get; }

    /// <summary><see cref="NotPostQuantum"/> and the outdated algorithms: what gets the "!". Empty when all is well.</summary>
    public IReadOnlyList<string> Issues { get; }

    /// <summary>For the status bar: key exchange and cipher, without the vendor suffixes.</summary>
    public string Summary => $"{Short(KeyExchange)} · {Short(Cipher)}";

    /// <summary>What's wrong and what fixes it, or that nothing is.</summary>
    public string Explanation
    {
        get
        {
            var lines = new List<string>();
            if (!IsPostQuantum)
                lines.Add("Not post-quantum. Update the server to OpenSSH 9.0 or newer, or turn on mlkem768x25519-sha256 in its SSH settings.");
            if (Outdated.Count > 0)
                lines.Add(IsPostQuantum
                    ? $"Outdated: {string.Join(", ", Outdated)}. Update the server's SSH software, or turn these off there."
                    : $"Also outdated: {string.Join(", ", Outdated)}.");
            return lines.Count == 0 ? "Post-quantum." : string.Join("\n", lines);
        }
    }

    /// <summary>
    /// Whether to warn. Not being post-quantum is said once for the whole app; an outdated algorithm once per connection,
    /// so a new one warns again.
    /// </summary>
    public bool ShouldWarn(bool warnedNotPostQuantum, IEnumerable<string>? outdatedWarnedAbout) =>
        (!IsPostQuantum && !warnedNotPostQuantum) || Outdated.Except(outdatedWarnedAbout ?? []).Any();

    private static string Short(string algorithm) => algorithm.Split('@')[0];
}
