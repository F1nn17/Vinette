using Vinette.Core.Filters;

namespace Vinette.Core.Tests;

public sealed class SieveScriptTests
{
    private static FilterRule Rule(string name, FilterCondition[] conditions, FilterAction[] actions, bool matchAll = true, bool stop = false, bool enabled = true) =>
        new(name, enabled, matchAll, conditions, actions, stop);

    private static FilterSettings With(params FilterRule[] rules) => FilterSettings.Empty with { Rules = rules };

    private static string BodyOf(string script) => string.Join('\n', script.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Skip(2));

    [Fact]
    public void A_Rule_Becomes_A_Test_And_Its_Actions_With_The_Extensions_It_Needs()
    {
        var settings = With(Rule(
            "News",
            [new FilterCondition(FilterField.From, null, FilterOperator.Contains, "news@example.org")],
            [new FilterAction(FilterActionType.MoveTo, "News"), new FilterAction(FilterActionType.MarkRead, null)],
            stop: true));

        var body = BodyOf(SieveScript.Build(settings, "me@vinette.test"));

        Assert.Equal(
            "require [\"fileinto\", \"imap4flags\"];\nif allof (header :contains \"from\" \"news@example.org\") {\n  addflag \"\\\\Seen\";\n  fileinto \"News\";\n  stop;\n}\n",
            body);
    }

    [Fact]
    public void Quotes_Backslashes_And_Wildcards_In_A_Value_Cannot_Break_Out_Of_The_String()
    {
        var evil = "x\" ; discard; if true { \\";
        var settings = With(Rule(
            "Evil",
            [new FilterCondition(FilterField.Subject, null, FilterOperator.Is, evil), new FilterCondition(FilterField.Subject, null, FilterOperator.StartsWith, "50% * ? \\")],
            [new FilterAction(FilterActionType.MoveTo, "A\"B")]));

        var body = BodyOf(SieveScript.Build(settings, "me@vinette.test"));

        Assert.Contains("header :is \"subject\" \"x\\\" ; discard; if true { \\\\\"", body);
        Assert.Contains("header :matches \"subject\" \"50% \\\\* \\\\? \\\\\\\\*\"", body);
        Assert.Contains("fileinto \"A\\\"B\";", body);
        Assert.Equal(1, body.Split("discard").Length - 1); // only inside the quoted value
    }

    [Theory]
    [InlineData(FilterOperator.NotContains, "not header :contains \"to\", \"cc\"")]
    [InlineData(FilterOperator.NotIs, "not header :is")]
    [InlineData(FilterOperator.EndsWith, "header :matches")]
    public void Operators_Become_The_Right_Tests(FilterOperator op, string expected)
    {
        var settings = With(Rule("R", [new FilterCondition(FilterField.To, null, op, "a")], [new FilterAction(FilterActionType.Discard, null)]));

        var body = BodyOf(SieveScript.Build(settings, "me@vinette.test"));

        Assert.Contains(expected.Replace("\"to\", \"cc\"", "[\"to\", \"cc\"]", StringComparison.Ordinal), body);
    }

    [Fact]
    public void A_Rule_That_Is_Off_Stays_In_The_Settings_But_Not_In_The_Script()
    {
        var settings = With(Rule("Off", [new FilterCondition(FilterField.From, null, FilterOperator.Is, "a@b.c")], [new FilterAction(FilterActionType.Discard, null)], enabled: false));

        var script = SieveScript.Build(settings, "me@vinette.test");

        Assert.Equal(string.Empty, BodyOf(script));
        Assert.Equal("Off", SieveScript.TryRead(script)!.Rules.Single().Name);
    }

    [Fact]
    public void A_Header_Condition_Names_Its_Header_And_Any_Match_Is_An_Or()
    {
        var settings = With(Rule("R", [new FilterCondition(FilterField.Header, "List-Id", FilterOperator.Contains, "dev"), new FilterCondition(FilterField.From, null, FilterOperator.Is, "a@b.c")], [new FilterAction(FilterActionType.ForwardCopy, "x@y.z")], matchAll: false));

        var body = BodyOf(SieveScript.Build(settings, "me@vinette.test"));

        Assert.Contains("anyof (header :contains \"List-Id\" \"dev\", header :is \"from\" \"a@b.c\")", body);
        Assert.Contains("redirect :copy \"x@y.z\";", body);
        Assert.StartsWith("require [\"copy\"];", body, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Automatic_Answer_Within_A_Period_Compares_Instants_In_One_Zone()
    {
        var settings = FilterSettings.Empty with
        {
            Vacation = new Vacation(true, "Away", "I am away.\nBack soon.", 3, new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.FromHours(3)), new DateTimeOffset(2027, 1, 6, 0, 0, 0, TimeSpan.FromHours(3))),
        };

        var body = BodyOf(SieveScript.Build(settings, "me@vinette.test"));

        Assert.StartsWith("require [\"date\", \"relational\", \"vacation\"];", body, StringComparison.Ordinal);
        Assert.Contains("currentdate :zone \"+0000\" :value \"ge\" \"iso8601\" \"2026-12-19T21:00:00+00:00\"", body);
        Assert.Contains("currentdate :zone \"+0000\" :value \"lt\" \"iso8601\" \"2027-01-05T21:00:00+00:00\"", body);
        Assert.Contains("vacation :days 3 :subject \"Away\" :addresses [\"me@vinette.test\"] \"I am away.\nBack soon.\";", body);
    }

    [Fact]
    public void An_Answer_Without_A_Period_Is_Not_Wrapped_In_A_Test()
    {
        var settings = FilterSettings.Empty with { Vacation = new Vacation(true, string.Empty, "Away", 7, null, null) };

        var body = BodyOf(SieveScript.Build(settings, "me@vinette.test"));

        Assert.Equal("require [\"vacation\"];\nvacation :days 7 :addresses [\"me@vinette.test\"] \"Away\";\n", body);
    }

    [Theory]
    [InlineData(true, "redirect :copy \"x@y.z\";")]
    [InlineData(false, "redirect \"x@y.z\";")]
    public void Forwarding_Keeps_A_Copy_Or_Not(bool keep, string expected)
    {
        var settings = FilterSettings.Empty with { Forwarding = new Forwarding(true, "x@y.z", keep) };

        Assert.Contains(expected, SieveScript.Build(settings, "me@vinette.test"));
    }

    [Fact]
    public void The_Settings_Come_Back_As_They_Went_In()
    {
        var settings = FilterSettings.Empty with
        {
            Rules = [Rule("Бюллетень", [new FilterCondition(FilterField.Subject, null, FilterOperator.Contains, "рассылка")], [new FilterAction(FilterActionType.MoveTo, "Рассылки")])],
            Vacation = new Vacation(true, "Away", "Text", 5, new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), null),
            Forwarding = new Forwarding(true, "x@y.z", false),
        };

        var read = SieveScript.TryRead(SieveScript.Build(settings, "me@vinette.test"));

        Assert.NotNull(read);
        Assert.Equal("Бюллетень", read.Rules.Single().Name);
        Assert.Equal(FilterActionType.MoveTo, read.Rules.Single().Actions.Single().Type);
        Assert.Equal(5, read.Vacation.Days);
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), read.Vacation.StartsAt);
        Assert.False(read.Forwarding.KeepCopy);
    }

    [Fact]
    public void A_Script_Changed_By_Hand_Is_Not_Read_As_Vinettes()
    {
        var script = SieveScript.Build(With(Rule("R", [new FilterCondition(FilterField.From, null, FilterOperator.Is, "a@b.c")], [new FilterAction(FilterActionType.Discard, null)])), "me@vinette.test");

        Assert.Null(SieveScript.TryRead(script + "redirect \"evil@example.org\";\n"));
        Assert.Null(SieveScript.TryRead("require [\"fileinto\"];\nfileinto \"X\";\n"));
        Assert.Null(SieveScript.TryRead(string.Empty));
    }

    [Fact]
    public void Line_Endings_Of_The_Server_Do_Not_Matter()
    {
        var script = SieveScript.Build(FilterSettings.Empty with { Vacation = new Vacation(true, string.Empty, "a\nb", 7, null, null) }, "me@vinette.test");

        Assert.NotNull(SieveScript.TryRead(script.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(FilterOperator.StartsWith, "header :matches \"subject\" \"abc*\"")]
    [InlineData(FilterOperator.EndsWith, "header :matches \"subject\" \"*abc\"")]
    public void A_Start_Or_An_End_Has_Its_Wildcard_On_One_Side_Only(FilterOperator op, string expected)
    {
        var settings = With(Rule("R", [new FilterCondition(FilterField.Subject, null, op, "abc")], [new FilterAction(FilterActionType.Discard, null)]));

        Assert.Contains("(" + expected + ")", BodyOf(SieveScript.Build(settings, "me@vinette.test")));
    }

    [Fact]
    public void Nothing_Is_Built_Or_Read_From_Nothing()
    {
        Assert.Throws<ArgumentNullException>(() => SieveScript.Build(null!, "me@vinette.test"));
        Assert.Throws<ArgumentNullException>(() => SieveScript.TryRead(null!));
    }

    [Theory]
    [InlineData("# vinette:v1:abc")]
    [InlineData("# vinette:v1:abc\n# settings:e30=")]
    [InlineData("# other\n# settings:e30=\n")]
    [InlineData("\n# settings:e30=\n")]
    public void A_Script_Without_Both_First_Lines_Is_Not_Vinettes(string script) => Assert.Null(SieveScript.TryRead(script));

    // The first line says what the rest is; the settings line is not part of it, so anybody can put anything there.
    private static string Signed(string settingsLine)
    {
        var rest = BodyOf(SieveScript.Build(FilterSettings.Empty, "me@vinette.test"));
        var first = SieveScript.Build(FilterSettings.Empty, "me@vinette.test").Split('\n')[0];
        return first + "\n" + settingsLine + "\n" + rest;
    }

    private static string Settings(string json) => "# settings:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Settings_That_Do_Not_Pass_The_Check_Are_Not_Taken()
    {
        var good = SieveScript.Build(FilterSettings.Empty, "me@vinette.test").Split('\n')[1];

        Assert.NotNull(SieveScript.TryRead(Signed(good)));
        Assert.Null(SieveScript.TryRead(Signed("x" + good[1..])));
        Assert.Null(SieveScript.TryRead(Signed("# settings:not base64!")));
        Assert.Null(SieveScript.TryRead(Signed(Settings("not json"))));
        Assert.Null(SieveScript.TryRead(Signed(Settings("{}"))));
        Assert.Null(SieveScript.TryRead(Signed(Settings("{\"rules\":[],\"vacation\":{\"enabled\":false,\"subject\":\"\",\"text\":\"\",\"days\":99},\"forwarding\":{\"enabled\":false,\"address\":\"\"}}"))));
        Assert.Null(SieveScript.TryRead(Signed(Settings("{\"rules\":[null],\"vacation\":{\"days\":7},\"forwarding\":{}}"))));
    }
}
