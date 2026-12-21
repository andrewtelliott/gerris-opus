using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>G-289: the git scan cache holds at most its capacity and evicts the oldest entry first.</summary>
[TestClass]
public sealed class BoundedMapTests
{
    [TestMethod]
    public void Set_ThirdEntryIntoCapacityTwo_EvictsOldestAndKeepsNewer()
    {
        var map = new BoundedMap<string, int>(2);

        map.Set("a", 1);
        map.Set("b", 2);
        map.Set("c", 3);

        Assert.IsFalse(map.TryGet("a", out _));
        Assert.IsTrue(map.TryGet("b", out var b));
        Assert.AreEqual(2, b);
        Assert.IsTrue(map.TryGet("c", out var c));
        Assert.AreEqual(3, c);
    }

    [TestMethod]
    public void Set_ExistingKeyWhenFull_ReplacesValueWithoutEvicting()
    {
        var map = new BoundedMap<string, int>(2);

        map.Set("a", 1);
        map.Set("b", 2);
        map.Set("a", 10);

        Assert.IsTrue(map.TryGet("a", out var a));
        Assert.AreEqual(10, a);
        Assert.IsTrue(map.TryGet("b", out _));
    }

    [TestMethod]
    public void Set_OverCapacityOfThree_NeverHoldsMoreThanCapacity()
    {
        var map = new BoundedMap<string, int>(3);

        for (var i = 0; i < 10; i++)
        {
            map.Set(i.ToString(), i);
        }

        var held = Enumerable.Range(0, 10).Count(i => map.TryGet(i.ToString(), out _));
        Assert.AreEqual(3, held);
        Assert.IsTrue(map.TryGet("9", out _));
    }
}
