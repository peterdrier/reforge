using Reforge.Commands;

namespace Reforge.Tests;

public class NarrowInterfaceBindingTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Theory]
    [InlineData("from x in _dep where x > 0 select x", "Where")]
    [InlineData("from x in _dep select x + 1", "Select")]
    public async Task RefusesChangingLinqQueryFromQueryableToEnumerable(string query, string method)
    {
        await AssertRedirectedAsync($$"""
            using System.Collections.Generic;
            using System.Linq;

            public interface INarrow : IEnumerable<int> { }
            public interface IWide : INarrow, IQueryable<int> { }

            public class Consumer
            {
                private readonly IWide _dep;
                public Consumer(IWide dep) => _dep = dep;
                public IEnumerable<int> Read() => {{query}};
            }
            """, "Queryable", "Enumerable", method);
    }

    [Fact]
    public async Task RefusesChangingTheForeachEnumerator()
    {
        await AssertRedirectedAsync("""
            using System.Collections.Generic;

            public interface INarrow { IEnumerator<int> GetEnumerator(); }
            public interface IWide : INarrow { new IEnumerator<int> GetEnumerator(); }

            public class Consumer(IWide dep)
            {
                public void Read()
                {
                    foreach (var item in dep) { }
                }
            }
            """, "IWide.GetEnumerator", "INarrow.GetEnumerator");
    }

    [Fact]
    public async Task RefusesChangingTheAwaiter()
    {
        await AssertRedirectedAsync("""
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;

            public interface INarrow { TaskAwaiter<int> GetAwaiter(); }
            public interface IWide : INarrow { new TaskAwaiter<int> GetAwaiter(); }

            public class Consumer(IWide dep)
            {
                public async Task<int> Read() => await dep;
            }
            """, "IWide.GetAwaiter", "INarrow.GetAwaiter");
    }

    [Theory]
    [InlineData("await using (dep) { }")]
    [InlineData("await using var resource = dep;")]
    public async Task RefusesChangingTheAsyncDisposalMethod(string statement)
    {
        await AssertRedirectedAsync($$"""
            using System.Threading.Tasks;

            public interface INarrow { ValueTask DisposeAsync(); }
            public interface IWide : INarrow { new ValueTask DisposeAsync(); }

            public class Consumer(IWide dep)
            {
                public async Task Read()
                {
                    {{statement}}
                }
            }
            """, "IWide.DisposeAsync", "INarrow.DisposeAsync");
    }

    [Theory]
    [InlineData("var ((first, second), third) = (dep, 3); return first + second + third;")]
    [InlineData("return dep is (> 0, > 0) ? 1 : 0;")]
    public async Task RefusesChangingTheDeconstructionMethod(string statement)
    {
        await AssertRedirectedAsync($$"""
            public interface INarrow { void Deconstruct(out int first, out int second); }
            public interface IWide : INarrow { new void Deconstruct(out int first, out int second); }

            public class Consumer(IWide dep)
            {
                public int Read()
                {
                    {{statement}}
                }
            }
            """, "IWide.Deconstruct", "INarrow.Deconstruct");
    }

    [Fact]
    public async Task RefusesChangingTheCollectionInitializerAddOverload()
    {
        await AssertRedirectedAsync("""
            using System.Collections.Generic;

            public interface INarrow { }
            public interface IWide : INarrow { }

            public class Items : List<object>
            {
                public void Add(IWide value) { }
                public void Add(INarrow value) { }
            }

            public class Consumer(IWide dep)
            {
                public Items Read() => new Items { dep };
            }
            """, "Items.Add(IWide)", "Items.Add(INarrow)");
    }

    [Fact]
    public async Task PreservesImplicitCallsWhenTheirTargetsStayTheSame()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Consumer.cs", """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;

            public interface INarrow : IEnumerable<int>, IDisposable, IAsyncDisposable
            {
                TaskAwaiter<int> GetAwaiter();
                void Deconstruct(out int first, out int second);
            }

            public interface IWide : INarrow { }

            public class Consumer(IWide dep)
            {
                public async Task<int> Read()
                {
                    using var resource = dep;
                    await using (dep) { }
                    await using var asyncResource = dep;
                    foreach (var item in dep) { }
                    var query = from item in dep where item > 0 select item * 2;
                    var (first, second) = dep;
                    var items = new List<INarrow> { dep };
                    return first + second + await dep;
                }
            }
            """)]));

        var plan = await NarrowInterfaceCommand.PlanAsync(box.Solution, "Consumer", "IWide", "INarrow", Ct);
        var report = await TransformRunner.ExecuteAsync(box.Solution, plan, apply: true, Ct);

        Assert.True(report.Applied, report.Message);
        Assert.Empty(report.CompileErrors);
        Assert.Contains("public class Consumer(INarrow dep)", box.Read("App", "Consumer.cs"));
    }

    private static async Task AssertRedirectedAsync(string source, params string[] targets)
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Consumer.cs", source)]));
        var before = box.Bytes("App", "Consumer.cs");
        var plan = await NarrowInterfaceCommand.PlanAsync(box.Solution, "Consumer", "IWide", "INarrow", Ct);
        var report = await TransformRunner.ExecuteAsync(box.Solution, plan, apply: true, Ct);

        Assert.False(report.Applied);
        Assert.Empty(report.CompileErrors);
        Assert.Contains("would bind to", report.Message);
        foreach (var target in targets)
            Assert.Contains(target, report.Message);
        Assert.Equal(before, box.Bytes("App", "Consumer.cs"));
    }
}
