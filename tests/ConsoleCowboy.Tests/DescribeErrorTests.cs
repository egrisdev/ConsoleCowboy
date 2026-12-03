using System.Net.Sockets;
using ConsoleCowboy.Core.Ssh;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace ConsoleCowboy.Tests;

public sealed class DescribeErrorTests
{
    /// <summary>As SSH.NET reports a lost connection: Windows' own words, with the cause inside.</summary>
    [Theory]
    [InlineData(SocketError.ConnectionAborted, "network changed")]
    [InlineData(SocketError.ConnectionReset, "cut the connection")]
    [InlineData(SocketError.TimedOut, "timed out")]
    [InlineData(SocketError.NetworkUnreachable, "network or VPN")]
    [InlineData(SocketError.HostUnreachable, "network or VPN")]
    public void LostConnection_SaysWhatHappened(SocketError error, string expected)
    {
        var cause = new SocketException((int)error);
        var text = SshConnector.DescribeError(new SshConnectionException(cause.Message, DisconnectReason.ConnectionLost, cause));
        Assert.Contains(expected, text);
        Assert.DoesNotContain(cause.Message, text);
        Assert.DoesNotContain("SSH connection error", text);
    }

    [Fact]
    public void ConnectionClosedByTheServer_SaysSo() =>
        Assert.Contains("without saying why", SshConnector.DescribeError(
            new SshConnectionException("An established connection was aborted by the server.", DisconnectReason.ConnectionLost)));

    [Fact]
    public void SendingOnALostConnection_SaysItWasLost() =>
        Assert.Equal("The connection was lost.", SshConnector.DescribeError(new SshConnectionException("Client not connected.")));

    [Fact]
    public void OtherErrors_KeepTheServersWords() =>
        Assert.Contains("Too many logins", SshConnector.DescribeError(
            new SshConnectionException("The connection was closed by the server: Too many logins (TooManyConnections).", DisconnectReason.TooManyConnections)));
}
