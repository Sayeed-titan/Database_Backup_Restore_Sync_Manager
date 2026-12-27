using PgBackupManager.Core.Services;

namespace PgBackupManager.Tests;

// When Sync must DROP + CREATE a routine because CREATE OR REPLACE would fail with 42P13.
public class RoutineRecreateTests
{
    private static SchemaSyncRunner.RoutineShape Shape(string returns = "SETOF record", string[]? cols = null, string[]? names = null, int defaults = 0) =>
        new("f(p_id bigint)", "f(bigint)", 1, returns, cols ?? new[] { "id bigint", "name text" }, names ?? new[] { "p_id" }, defaults);

    [Fact]
    public void SameShape_IsReplaced() => Assert.Null(SchemaSyncRunner.RecreateReason(Shape(), Shape()));

    [Fact]
    public void ChangedReturnColumns_NamesWhatChanged() =>
        Assert.Equal("return columns change (new: amount numeric; gone: name text)",
            SchemaSyncRunner.RecreateReason(Shape(cols: new[] { "id bigint", "amount numeric" }), Shape()));

    [Fact]
    public void ReorderedReturnColumns_AreRecreated() =>
        Assert.Equal("return columns change (different order)",
            SchemaSyncRunner.RecreateReason(Shape(cols: new[] { "name text", "id bigint" }), Shape()));

    [Fact]
    public void ChangedReturnType_IsRecreated() =>
        Assert.Equal("return type changes from bigint to numeric",
            SchemaSyncRunner.RecreateReason(Shape("numeric", Array.Empty<string>()), Shape("bigint", Array.Empty<string>())));

    [Fact]
    public void RenamedSingleReturnColumn_IsReplaced() =>
        Assert.Null(SchemaSyncRunner.RecreateReason(Shape("SETOF text", new[] { "a text" }), Shape("SETOF text", new[] { "b text" })));

    [Fact]
    public void ProcedureOutParameterAdded_IsRecreated() =>
        Assert.Equal("return columns change (new: msg text)",
            SchemaSyncRunner.RecreateReason(Shape("procedure", new[] { "msg text" }), Shape("procedure", Array.Empty<string>())));

    [Fact]
    public void RenamedParameter_IsRecreated_ButNamingAnUnnamedOneIsNot()
    {
        Assert.Equal("parameter p_id is now p_no", SchemaSyncRunner.RecreateReason(Shape(names: new[] { "p_no" }), Shape()));
        Assert.Equal("parameter p_id is now unnamed", SchemaSyncRunner.RecreateReason(Shape(names: Array.Empty<string>()), Shape()));
        Assert.Null(SchemaSyncRunner.RecreateReason(Shape(), Shape(names: new[] { "" })));
    }

    [Fact]
    public void OnlyRemovingADefault_IsRecreated()
    {
        Assert.Equal("a parameter default is removed", SchemaSyncRunner.RecreateReason(Shape(), Shape(defaults: 1)));
        Assert.Null(SchemaSyncRunner.RecreateReason(Shape(defaults: 1), Shape()));
    }
}
