using PerformanceEnhancer.Core.Pools;
using PerformanceEnhancer.Core.Utils;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class P1CoreHelpersTests {
  [Theory]
  [InlineData(0b0101, 0b0001, true)]
  [InlineData(0b0101, 0b0101, true)]
  [InlineData(0b0101, 0b0010, false)]
  [InlineData(0b0101, 0b0110, false)]
  [InlineData(0b0000, 0b0000, true)]
  public void EnumFlagHelperMatchesHasFlagSemantics(
    int value,
    int flag,
    bool expected) {
    Assert.Equal(expected, EnumFlagHelper.HasFlag(value, flag));
  }

  [Fact]
  public void ThreadStaticArraySlotsReusesAndClearsBoolArrays() {
    ThreadStaticArraySlots.ResetCurrentThread();
    bool[] a = ThreadStaticArraySlots.RentClearedBoolArray(16);
    a[3] = true;

    // Cycle through remaining 3 slots to return to slot 0.
    _ = ThreadStaticArraySlots.RentClearedBoolArray(16);
    _ = ThreadStaticArraySlots.RentClearedBoolArray(16);
    _ = ThreadStaticArraySlots.RentClearedBoolArray(16);

    bool[] reused = ThreadStaticArraySlots.RentClearedBoolArray(16);
    Assert.Same(a, reused);
    Assert.False(reused[3]);
    Assert.Same(
      Array.Empty<bool>(), ThreadStaticArraySlots.RentClearedBoolArray(0));
    ThreadStaticArraySlots.ResetCurrentThread();
  }
}
