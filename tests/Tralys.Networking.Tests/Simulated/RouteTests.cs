using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Endpoints;

namespace Tralys.Networking.Tests.Simulated;

public class RouteTests
{
    static readonly SimPath wifi = new() { Delay = TimeSpan.FromMilliseconds(20) };

    [Test]
    [DisplayName(
        "M2: a device whose addresses of the other family come and go leaves a session alone: on IPv6 $isOnV6"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OtherFamilysAddresses(bool isOnV6)
    {
        using var place = new SimPlace(56);
        var network = new TwoFamilies();
        var client = place.Connect(wifi, change: network.Under);
        place.Until(() => client.IsUp);
        if (isOnV6)
        {
            (network.HasV4, network.HasV6) = (false, true);
            client.Client.OnAddressesChanged();
            place.Until(() => !client.Connection.RemoteAddress.IsV4);
        }
        place.Pass(TimeSpan.FromSeconds(3));
        client.Heard.Clear();
        var before = (network.Opened, client.Connection.Stats.PacketsSent);
        foreach (var has in (bool[])[true, false])
        {
            if (isOnV6)
                network.HasV4 = has;
            else
                network.HasV6 = has;
            client.Client.OnAddressesChanged();
            place.Settle();
        }

        await Assert.That((network.Opened, client.Connection.Stats.PacketsSent)).IsEqualTo(before);
        await Assert.That(client.Heard).IsEmpty();
    }

    [Test]
    [DisplayName(
        "M2: a session whose way out is gone, or leaves from another address, looks for the next at once: another address $isReplaced"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LosesItsRoute(bool isReplaced)
    {
        using var place = new SimPlace(57);
        var network = new TwoFamilies();
        var client = place.Connect(wifi, change: isReplaced ? null : network.Under);
        place.Until(() => client.IsUp && place.AtServer.Has(ReceivedKind.Up));
        place.Pass(TimeSpan.FromSeconds(1));
        client.Device.Roam();
        (network.HasV4, network.HasV6) = (false, true);
        client.Client.OnAddressesChanged();
        var took = place.Until(() => place.AtServer.Has(ReceivedKind.AddressChanged));

        await Assert.That(took.TotalSeconds).IsLessThan(0.5);
    }

    [Test]
    [DisplayName(
        "M2: a silent session takes any change of addresses for a reason to open another socket at once"
    )]
    public async Task ChangesWhileSilent()
    {
        using var place = new SimPlace(58);
        var network = new TwoFamilies();
        var client = place.Connect(wifi, change: network.Under);
        place.Until(() => client.IsUp);
        client.Device.Path = wifi with { IsUp = false };
        place.Until(() => client.Connection.IsSilent);
        // Sockets are opened 0, 1, 2 and 4 s into a silence, and the next at 6 s.
        place.Pass(TimeSpan.FromSeconds(5.2));
        var before = network.Opened;
        client.Client.OnAddressesChanged();
        place.Settle();

        await Assert.That(network.Opened).IsEqualTo(before + 1);
    }

    [Test]
    [DisplayName(
        "M2: a report that some address changed does not hide that the network has, in whichever order they come: $isFirst"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BothReports(bool isFirst)
    {
        using var place = new SimPlace(59);
        var client = place.Connect(wifi);
        place.Until(() => client.IsUp);
        place.Pass(TimeSpan.FromSeconds(1));
        if (isFirst)
            client.Client.OnAddressesChanged();
        client.Client.OnNetworkChanged();
        if (!isFirst)
            client.Client.OnAddressesChanged();
        place.Settle();

        await Assert.That(client.Connection.IsSilent).IsTrue();
    }
}
