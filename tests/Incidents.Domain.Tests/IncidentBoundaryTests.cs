using Incidents.Domain;

namespace Incidents.Domain.Tests;

public class IncidentBoundaryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    // 這個檔案的 test 是 AI 依照 Stryker 存活的 mutant 產生，再經過人工 review。
    // 錯誤訊息會放進 ProblemDetails.detail 回給呼叫端（包括 MCP agent），所以訊息文字也要測。
    // Actor 剛好 256 字那個 test 擋不到 `>` 改 `>=`：剛好 256 字時截斷前後一樣，是等價 mutant。

    private static Incident NewIncident() => Incident.Report("機台 A3 溫度過高", "超過 90 度", "reporter", T0);

    private static Incident AssignedIncident()
    {
        var incident = NewIncident();
        incident.Assign("Alice", "lead", T0);
        return incident;
    }

    // ---------- Report：標題 ----------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Report_empty_title_message_is_exact(string? title)
    {
        var ex = Assert.Throws<DomainException>(() => Incident.Report(title!, "", "reporter", T0));

        Assert.Equal("標題不能是空的。", ex.Message);
    }

    [Fact]
    public void Report_title_of_exactly_max_length_is_accepted()
    {
        var title = new string('x', Incident.TitleMaxLength);

        var incident = Incident.Report(title, "", "reporter", T0);

        Assert.Equal(title, incident.Title);
    }

    [Fact]
    public void Report_title_one_over_max_length_is_rejected_with_message()
    {
        var title = new string('x', Incident.TitleMaxLength + 1);

        var ex = Assert.Throws<DomainException>(() => Incident.Report(title, "", "reporter", T0));

        Assert.Equal($"標題不能超過 {Incident.TitleMaxLength} 個字。", ex.Message);
    }

    [Fact]
    public void Report_title_is_trimmed_before_length_check()
    {
        var core = new string('x', Incident.TitleMaxLength);

        var incident = Incident.Report("  " + core + "  ", "", "reporter", T0);

        Assert.Equal(core, incident.Title);
    }

    // ---------- Report：說明 ----------

    [Fact]
    public void Report_null_description_becomes_empty_string()
    {
        var incident = Incident.Report("標題", null!, "reporter", T0);

        Assert.Equal("", incident.Description);
    }

    [Fact]
    public void Report_description_is_trimmed()
    {
        var incident = Incident.Report("標題", "  說明  ", "reporter", T0);

        Assert.Equal("說明", incident.Description);
    }

    [Fact]
    public void Report_description_of_exactly_max_length_is_accepted()
    {
        var text = new string('d', Incident.TextMaxLength);

        var incident = Incident.Report("標題", " " + text + " ", "reporter", T0);

        Assert.Equal(text, incident.Description);
    }

    [Fact]
    public void Report_description_one_over_max_length_is_rejected_with_message()
    {
        var text = new string('d', Incident.TextMaxLength + 1);

        var ex = Assert.Throws<DomainException>(() => Incident.Report("標題", text, "reporter", T0));

        Assert.Equal($"說明不能超過 {Incident.TextMaxLength} 個字。", ex.Message);
    }

    // ---------- Assign ----------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Assign_without_assignee_is_rejected_with_message(string? assignee)
    {
        var incident = NewIncident();

        var ex = Assert.Throws<DomainException>(() => incident.Assign(assignee!, "lead", T0));

        Assert.Equal("要指定處理人。", ex.Message);
        Assert.Equal(IncidentStatus.Open, incident.Status);
        Assert.Null(incident.AssignedTo);
    }

    [Fact]
    public void Assign_name_of_exactly_max_length_is_accepted()
    {
        var incident = NewIncident();
        var name = new string('n', Incident.AssigneeMaxLength);

        incident.Assign(name, "lead", T0);

        Assert.Equal(name, incident.AssignedTo);
        Assert.Equal(IncidentStatus.Assigned, incident.Status);
    }

    [Fact]
    public void Assign_name_one_over_max_length_is_rejected_with_message()
    {
        var incident = NewIncident();
        var name = new string('n', Incident.AssigneeMaxLength + 1);

        var ex = Assert.Throws<DomainException>(() => incident.Assign(name, "lead", T0));

        Assert.Equal($"處理人名稱不能超過 {Incident.AssigneeMaxLength} 個字。", ex.Message);
        Assert.Equal(IncidentStatus.Open, incident.Status);
    }

    [Fact]
    public void Assign_name_is_trimmed_before_length_check_and_stored_trimmed()
    {
        var incident = NewIncident();
        var name = new string('n', Incident.AssigneeMaxLength);

        incident.Assign("  " + name + "  ", "lead", T0);

        Assert.Equal(name, incident.AssignedTo);
    }

    // ---------- Resolve ----------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Resolve_without_resolution_is_rejected_with_message(string? resolution)
    {
        var incident = AssignedIncident();

        var ex = Assert.Throws<DomainException>(() => incident.Resolve(resolution!, "lead", T0));

        Assert.Equal("結案要寫處理結果。", ex.Message);
        Assert.Equal(IncidentStatus.Assigned, incident.Status);
        Assert.Null(incident.Resolution);
    }

    [Fact]
    public void Resolve_text_of_exactly_max_length_is_accepted()
    {
        var incident = AssignedIncident();
        var text = new string('r', Incident.TextMaxLength);

        incident.Resolve(text, "lead", T0);

        Assert.Equal(IncidentStatus.Resolved, incident.Status);
        Assert.Equal(text, incident.Resolution);
    }

    [Fact]
    public void Resolve_text_one_over_max_length_is_rejected_with_message()
    {
        var incident = AssignedIncident();
        var text = new string('r', Incident.TextMaxLength + 1);

        var ex = Assert.Throws<DomainException>(() => incident.Resolve(text, "lead", T0));

        Assert.Equal($"處理結果不能超過 {Incident.TextMaxLength} 個字。", ex.Message);
        Assert.Equal(IncidentStatus.Assigned, incident.Status);
    }

    [Fact]
    public void Resolve_text_is_trimmed_before_length_check_and_stored_trimmed()
    {
        var incident = AssignedIncident();
        var text = new string('r', Incident.TextMaxLength);

        incident.Resolve("  " + text + "  ", "lead", T0);

        Assert.Equal(text, incident.Resolution);
    }

    // ---------- Actor（by） ----------

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void Blank_actor_is_rejected_with_message(string? by)
    {
        var ex = Assert.Throws<DomainException>(() => Incident.Report("標題", "", by!, T0));

        Assert.Equal("要知道是誰做的。", ex.Message);
    }

    [Fact]
    public void Blank_actor_is_rejected_on_assign_and_resolve_too()
    {
        var incident = NewIncident();
        var ex1 = Assert.Throws<DomainException>(() => incident.Assign("Alice", " ", T0));
        Assert.Equal("要知道是誰做的。", ex1.Message);

        incident.Assign("Alice", "lead", T0);
        var ex2 = Assert.Throws<DomainException>(() => incident.Resolve("ok", " ", T0));
        Assert.Equal("要知道是誰做的。", ex2.Message);
    }

    [Fact]
    public void Actor_longer_than_max_length_is_truncated()
    {
        var by = new string('a', Incident.ActorMaxLength + 50);

        var incident = Incident.Report("標題", "", by, T0);

        var expected = new string('a', Incident.ActorMaxLength);
        Assert.Equal(expected, incident.ReportedBy);
        Assert.Equal(expected, Assert.Single(incident.PendingEvents).ChangedBy);
    }

    [Fact]
    public void Actor_of_exactly_max_length_is_kept_intact()
    {
        var by = new string('a', Incident.ActorMaxLength);

        var incident = Incident.Report("標題", "", by, T0);

        Assert.Equal(by, incident.ReportedBy);
    }

    [Fact]
    public void Actor_is_trimmed_before_truncation()
    {
        var core = new string('a', Incident.ActorMaxLength);

        var incident = Incident.Report("標題", "", "  " + core + "  ", T0);

        Assert.Equal(core, incident.ReportedBy);
    }

    // ---------- InvalidStatusTransitionException ----------

    [Fact]
    public void Invalid_transition_message_describes_states_and_order()
    {
        var incident = NewIncident();

        var ex = Assert.Throws<InvalidStatusTransitionException>(() => incident.Resolve("x", "lead", T0));

        Assert.Equal("不能從 Open 變成 Resolved，狀態要照 Open → Assigned → Resolved 的順序走。", ex.Message);
    }

}
