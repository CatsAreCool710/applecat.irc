// AppleCat.Irc, an IRC library for .NET
// Copyright (C) 2026 Jeremiah Ticket
//
// This program is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// This program is distributed in the hope that it will be useful, but WITHOUT ANY
// WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License along with
// this program. If not, see <https://www.gnu.org/licenses/>.
//
// SPDX-License-Identifier: GPL-3.0-or-later

using AppleCat.Irc.Net;

namespace AppleCat.Irc.Tests;

public sealed class TurnTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Networks_on_one_server_follow_each_other()
    {
        var turns = new ConnectionTurns();
        var networks = Enumerable.Range(0, 4).Select(_ => new object()).ToList();
        Assert.Equal([0, 2, 4, 6], networks.Select(n => turns.Take("znc.test", n, Noon).TotalSeconds));
        Assert.Equal(TimeSpan.Zero, turns.Take("other.test", new object(), Noon));
        Assert.Equal(3, turns.Take("ZNC.test", networks[0], Noon.AddSeconds(5)).TotalSeconds);
        Assert.Equal(TimeSpan.Zero, turns.Take("znc.test", networks[1], Noon.AddMinutes(1)));
    }

    [Fact]
    public void A_network_does_not_wait_for_itself_or_for_a_clock_set_back()
    {
        var turns = new ConnectionTurns();
        var network = new object();
        turns.Take("irc.test", network, Noon);
        Assert.Equal(TimeSpan.Zero, turns.Take("irc.test", network, Noon));
        Assert.Equal(TimeSpan.Zero, turns.Take("irc.test", new object(), Noon.AddDays(-1)));
    }

    [Fact]
    public async Task A_network_connects_when_its_turn_comes()
    {
        var turns = new ConnectionTurns();
        await using var test = new Pretend(turns: turns);
        turns.Take("irc.test", new object(), test.Clock.GetUtcNow());
        test.Network.Connect();
        await test.Settle();
        Assert.Equal(ConnectionState.Connecting, test.Network.State);
        Assert.False(test.HasNewConnection);
        await test.AcceptLater();
    }

    [Fact]
    public async Task A_network_that_is_waiting_can_be_stopped()
    {
        var turns = new ConnectionTurns();
        await using var test = new Pretend(turns: turns);
        turns.Take("irc.test", new object(), test.Clock.GetUtcNow());
        test.Network.Connect();
        await test.Settle();
        await test.Network.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        test.Clock.Advance(TimeSpan.FromMinutes(1));
        await test.Settle();
        Assert.Equal(ConnectionState.Disconnected, test.Network.State);
        Assert.False(test.HasNewConnection);
    }
}
