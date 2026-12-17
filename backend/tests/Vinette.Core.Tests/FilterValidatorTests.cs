using Vinette.Core.Filters;

namespace Vinette.Core.Tests;

public sealed class FilterValidatorTests
{
    private static FilterRule Good() => new("R", true, true, [new FilterCondition(FilterField.From, null, FilterOperator.Contains, "a")], [new FilterAction(FilterActionType.MoveTo, "X")], false);

    private static string? Check(FilterRule rule) => FilterValidator.CheckRules([rule]);

    [Fact]
    public void A_Good_Rule_Passes() => Assert.Null(Check(Good()));

    [Theory]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    [InlineData("")]
    public void A_Condition_Text_Is_One_Line_And_Not_Empty(string value) =>
        Assert.NotNull(Check(Good() with { Conditions = [new FilterCondition(FilterField.From, null, FilterOperator.Contains, value)] }));

    [Theory]
    [InlineData("X-Spam\r\nBcc: a@b.c")]
    [InlineData("a b")]
    [InlineData("")]
    public void A_Header_Name_Is_A_Token(string name) =>
        Assert.NotNull(Check(Good() with { Conditions = [new FilterCondition(FilterField.Header, name, FilterOperator.Is, "x")] }));

    [Fact]
    public void A_Header_Name_Belongs_To_A_Header_Condition_Only() =>
        Assert.NotNull(Check(Good() with { Conditions = [new FilterCondition(FilterField.From, "X-A", FilterOperator.Is, "x")] }));

    [Theory]
    [InlineData("not an address")]
    [InlineData("a@b.c, d@e.f")]
    [InlineData("a@b.c\nBcc: d@e.f")]
    [InlineData("<a@b.c>")]
    public void A_Forward_Goes_To_One_Plain_Address(string address) =>
        Assert.NotNull(Check(Good() with { Actions = [new FilterAction(FilterActionType.ForwardCopy, address)] }));

    [Fact]
    public void Too_Many_Rules_Are_Refused() =>
        Assert.NotNull(FilterValidator.CheckRules(Enumerable.Repeat(Good(), FilterValidator.MaxRules + 1).ToList()));

    [Fact]
    public void An_Action_That_Takes_No_Text_Gets_None() =>
        Assert.NotNull(Check(Good() with { Actions = [new FilterAction(FilterActionType.Discard, "x")] }));

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public void Days_Are_One_To_Thirty(int days) =>
        Assert.NotNull(FilterValidator.CheckVacation(new Vacation(true, string.Empty, "Away", days, null, null)));

    [Fact]
    public void An_Answer_Needs_Text_Only_When_It_Is_On()
    {
        Assert.Null(FilterValidator.CheckVacation(new Vacation(false, string.Empty, string.Empty, 7, null, null)));
        Assert.NotNull(FilterValidator.CheckVacation(new Vacation(true, string.Empty, "  ", 7, null, null)));
    }

    [Fact]
    public void The_End_Is_After_The_Start() =>
        Assert.NotNull(FilterValidator.CheckVacation(new Vacation(true, string.Empty, "Away", 7, DateTimeOffset.UnixEpoch.AddDays(2), DateTimeOffset.UnixEpoch)));

    [Fact]
    public void The_Subject_Of_An_Answer_Is_One_Line() =>
        Assert.NotNull(FilterValidator.CheckVacation(new Vacation(true, "a\r\nBcc: x@y.z", "Away", 7, null, null)));

    [Fact]
    public void Forwarding_That_Is_On_Needs_An_Address()
    {
        Assert.NotNull(FilterValidator.CheckForwarding(new Forwarding(true, string.Empty, true)));
        Assert.Null(FilterValidator.CheckForwarding(new Forwarding(false, string.Empty, true)));
    }
}
