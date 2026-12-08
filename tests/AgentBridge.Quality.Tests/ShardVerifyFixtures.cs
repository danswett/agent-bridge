using Xunit;

// Fixtures for the shard verifier (S4, #4104): test class shapes that make "FullyQualifiedName~Term." match more than its own class, here so ShardVerifyTests can compare its matcher
// with a real `dotnet test --list-tests --filter`. Global namespace on purpose: the repo's common case, and the one where a term is inside another class's name.
public sealed class AnswerFlowTests
{
    [Fact]
    public void Plain() { }

    [Theory]
    [InlineData(1)]
    public void Themed(int value) => Assert.Equal(1, value);
}

public sealed class AgentAnswerFlowTests
{
    [Fact]
    public void Plain() { }
}

public sealed class OuterLookTests
{
    [Fact]
    public void Outer() { }

    public sealed class InnerLookTests
    {
        [Fact]
        public void Nested() { }
    }
}

public abstract class BaseLookTests<T>
{
    [Fact]
    public void FromBase() { }

    [Theory]
    [InlineData(1)]
    public void Generic<TValue>(TValue value) => Assert.NotNull(value);

    [Fact]
    internal static void StaticFromBase() { }
    [Fact]
    private void PrivateFromBase() { }
}

// xunit also runs static and private facts, and a static class's. This one's name holds two terms, so a plan listing them apart runs it twice.
namespace GateLeftLookTests
{
    public static class GateRightLookTests
    {
        [Fact]
        public static void StaticInStaticClass() { }
    }
}

public sealed class HiddenFactLookTests
{
    [Fact]
    public static void StaticFact() { }
    [Fact]
    private void PrivateFact() { }
}

// A base type from the ASP.NET Core shared framework, as Transport, Host and App tests have: unless the scan resolves it, a correct plan fails.
public sealed class SharedFrameworkLookHub : Microsoft.AspNetCore.SignalR.Hub { }

public sealed class DerivedLookTests : BaseLookTests<int>
{
    [Fact]
    public void Own() { }
}

// Abstract and never derived from: nothing runs it, so the verifier must not count it.
public abstract class AbstractNeverRunLookTests
{
    [Fact]
    public void Never() { }
}

// A custom Fact attribute: the one thing a scan for [Fact] and [Theory] by name misses (73 of Host.Tests' 4860 tests, in the S4 spike).
public sealed class CustomFactAttribute : FactAttribute { }

public sealed class CustomFactLookTests
{
    [CustomFact]
    public void Custom() { }
}
