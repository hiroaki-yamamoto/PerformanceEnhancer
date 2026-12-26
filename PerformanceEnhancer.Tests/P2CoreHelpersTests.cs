using PerformanceEnhancer.Core.Collections;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class P2CoreHelpersTests {
  [Fact]
  public void TryRandomByWeightMatchesDeterministicSelection() {
    var items = new List<(string Name, float Weight)> {
      ("zero", 0f),
      ("low", 1f),
      ("high", 3f),
      ("tailZero", 0f)
    };

    bool ok1 = ZeroAllocHelpers.TryRandomByWeight(
      items,
      static x => x.Weight,
      static () => 0.1f,
      out var pick1);
    Assert.True(ok1);
    Assert.Equal("low", pick1.Name);

    bool ok2 = ZeroAllocHelpers.TryRandomByWeight(
      items,
      static x => x.Weight,
      static () => 0.5f,
      out var pick2);
    Assert.True(ok2);
    Assert.Equal("high", pick2.Name);

    // Rounding past totalWeight must still select the last positive item.
    bool okEdge = ZeroAllocHelpers.TryRandomByWeight(
      items,
      static x => x.Weight,
      static () => 1.01f,
      out var pickEdge);
    Assert.True(okEdge);
    Assert.Equal("high", pickEdge.Name);

    bool okEmpty = ZeroAllocHelpers.TryRandomByWeight(
      new List<(string, float)>(),
      static x => x.Item2,
      static () => 0.5f,
      out _);
    Assert.False(okEmpty);
  }

  [Fact]
  public void RadialOffsetEnumeratorPreservesExactOrder() {
    var pattern = new (int X, int Z)[] {
      (0, 0), (1, 0), (-1, 0), (0, 1), (0, -1)
    };
    var visited = new List<(int, int)>();
    foreach ((int X, int Z) cell in
        new RadialOffsetEnumerator(pattern, 10, 20, 4)) {
      visited.Add((cell.X, cell.Z));
    }
    Assert.Equal(
      new[] { (10, 20), (11, 20), (9, 20), (10, 21) },
      visited);
  }
}
