using Tralys.Networking.Boundary;

namespace Tralys.Networking.Tests.Boundary;

public class BudgetTests
{
    const int Budget = 20;

    readonly PoisoningPool<Hardware> pool = new();
    readonly LoopSide<Hardware> loop;
    int links;

    public BudgetTests() => loop = new LoopSide<Hardware>(1, 1, 2, pool, Budget);

    [Test]
    [DisplayName(
        "H5: a queue that is closing goes before a healthy one that holds more, whoever closed it"
    )]
    [Arguments("the loop drains it")]
    [Arguments("another thread closes it")]
    [Arguments("it crossed its own cap")]
    public async Task ClosingQueue(string how)
    {
        var closing = Holding(blocks: 3);
        switch (how)
        {
            case "the loop drains it":
                loop.Close(closing, CloseWord.Drain(1));
                break;
            case "another thread closes it":
                closing.RequestClose(CloseWord.Drain(1));
                break;
            default:
                closing.Cap = 3 * Block.Size;
                break;
        }
        Append(closing, blocks: 1);
        var healthy = Enumerable.Range(0, 4).Select(_ => Holding(blocks: 5)).ToList();

        await Assert.That(healthy.Exists(IsShut)).IsFalse();
        await Assert.That(loop.BlocksCounted).IsEqualTo(20);
    }

    [Test]
    [DisplayName(
        "H5: a large append makes room for itself, or closes its own connection when that one would hold the most"
    )]
    public async Task LargeAppend()
    {
        var largest = Holding(blocks: 4);
        var small = Enumerable.Range(0, 8).Select(_ => Holding(blocks: 2)).ToList();
        var isAccepted = Append(small[0], blocks: 1);
        var isLargestClosed = IsShut(largest);
        var greedy = Holding(blocks: 1);
        var isGreedyAccepted = Append(greedy, blocks: 4);

        await Assert.That(isAccepted && isLargestClosed).IsTrue();
        await Assert.That(isGreedyAccepted).IsFalse();
        await Assert.That(IsShut(greedy)).IsTrue();
        await Assert.That(small.Exists(IsShut)).IsFalse();
    }

    [Test]
    [DisplayName("H5: sessions not logged in close first, the one asking for room included")]
    public async Task NotAdmitted()
    {
        var admitted = Holding(blocks: 16);
        var waiting = Holding(blocks: 4, isAdmitted: false);
        var isAccepted = Append(admitted, blocks: 1);
        var newcomer = NewLink(isAdmitted: false);
        var isNewcomerAccepted = Append(newcomer, blocks: 4);

        await Assert.That(isAccepted && IsShut(waiting)).IsTrue();
        await Assert.That(isNewcomerAccepted).IsFalse();
        await Assert.That(IsShut(admitted)).IsFalse();
    }

    [Test]
    [DisplayName(
        "H5: goodbyes are cut short before anyone healthy is, also when another thread began them"
    )]
    public async Task Goodbyes()
    {
        var leaving = Holding(blocks: 8);
        var healthy = Holding(blocks: 10);
        leaving.RequestClose(CloseWord.Drain(1));
        var isAccepted = Append(Holding(blocks: 1), blocks: 2);
        var isCutShort = new CloseWord(Hardware.Read(ref leaving.FromAnyone.Close)).IsAbort;

        await Assert.That(isAccepted && isCutShort).IsTrue();
        await Assert.That(IsShut(healthy)).IsFalse();
    }

    [Test]
    [DisplayName(
        "H5: queues saying goodbye to peers that acknowledge nothing do not pile up past the limit"
    )]
    public async Task PiledUpGoodbyes()
    {
        var links = new List<Link<Hardware>>();
        for (var i = 0; i < 100; i++)
        {
            links.Add(Holding(blocks: 15));
            loop.Close(links[^1], CloseWord.Drain(1));
        }
        var draining = links.Where(link =>
            !new CloseWord(Hardware.Read(ref link.FromAnyone.Close)).IsAbort
        );

        await Assert.That(draining.Sum(link => link.Held)).IsLessThanOrEqualTo(Budget);
    }

    [Test]
    [DisplayName("H5: nobody is closed for an append that would not fit even then")]
    public async Task ForNothing()
    {
        var waiting = Enumerable
            .Range(0, 4)
            .Select(_ => Holding(blocks: 1, isAdmitted: false))
            .ToList();
        var greedy = Holding(blocks: 12);
        var isAccepted = Append(greedy, blocks: 10);

        await Assert.That(isAccepted).IsFalse();
        await Assert.That(IsShut(greedy)).IsTrue();
        await Assert.That(waiting.Exists(IsShut)).IsFalse();
    }

    [Test]
    [DisplayName(
        "H5: where every append is asked about first, nobody is closed, and those who take nothing are refused while the others go on"
    )]
    public async Task AskedFirst()
    {
        // The least a server may be given: everybody's own, and one full queue.
        var many = Shared(budgetBlocks: (35 * 2) + 16, seats: 35);
        var stuck = Enumerable.Range(0, 30).Select(_ => Capped(many)).ToList();
        var taking = Enumerable.Range(0, 5).Select(_ => Capped(many)).ToList();
        var refused = 0;
        for (var i = 0; i < 100; i++)
        {
            stuck.ForEach(link => Offer(link));
            foreach (var link in taking)
            {
                refused += Offer(link) ? 0 : 1;
                Hardware.Write(ref link.FromWorker.Released, link.Appended);
            }
        }

        await Assert.That(many.Evicted).IsEqualTo(0);
        await Assert.That(stuck.Exists(link => many.Fits(link, Block.Size))).IsFalse();
        await Assert.That(stuck.Sum(link => link.Held)).IsGreaterThan((30 * 2) + 8);
        await Assert.That(refused).IsEqualTo(0);

        bool Offer(Link<Hardware> link) =>
            many.Fits(link, 2_000) && many.AppendMessage(link, new byte[2_000]);
    }

    [Test]
    [DisplayName(
        "H5: everybody has two blocks, also where others took more than their share unasked, and where there are seats without end"
    )]
    public async Task EverybodysOwn()
    {
        var few = Shared(budgetBlocks: 24, seats: 4);
        few.Append(Capped(few), [], new byte[16 * Block.Size]);
        few.Append(Capped(few), [], new byte[6 * Block.Size]);
        var endless = Shared(budgetBlocks: int.MaxValue, seats: int.MaxValue);

        await Assert.That(few.Fits(Capped(few), Block.Size)).IsTrue();
        await Assert.That(endless.Fits(Capped(endless), 4 * Block.Size)).IsTrue();
    }

    [Test]
    [DisplayName("H5: what has arrived at those with nothing more to say is there for others")]
    public async Task GoneQuiet()
    {
        var many = Shared(budgetBlocks: 122, seats: 11);
        for (var i = 0; i < 10; i++)
        {
            var quiet = Capped(many);
            many.Append(quiet, [], new byte[12 * Block.Size]);
            Hardware.Write(ref quiet.FromWorker.Released, quiet.Appended);
        }

        await Assert.That(many.Fits(Capped(many), 8 * Block.Size)).IsTrue();
    }

    LoopSide<Hardware> Shared(int budgetBlocks, int seats) =>
        new(1, 1, 2, pool, budgetBlocks, seats, largestQueue: 16 * Block.Size);

    Link<Hardware> Capped(LoopSide<Hardware> many)
    {
        var link = new Link<Hardware>(links++, many.Lanes[0], cap: 16 * Block.Size)
        {
            IsUp = true,
            IsAdmitted = true,
        };
        many.Open(link);
        return link;
    }

    static bool IsShut(Link<Hardware> link) => link.Ending != LinkEnding.Open;

    Link<Hardware> Holding(int blocks, bool isAdmitted = true)
    {
        var link = NewLink(isAdmitted);
        Append(link, blocks);
        return link;
    }

    Link<Hardware> NewLink(bool isAdmitted)
    {
        var link = new Link<Hardware>(links++, loop.Lanes[0])
        {
            IsUp = true,
            IsAdmitted = isAdmitted,
        };
        loop.Open(link);
        return link;
    }

    bool Append(Link<Hardware> link, int blocks) =>
        loop.Append(link, [], new byte[blocks * Block.Size]);
}
