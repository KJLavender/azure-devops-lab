using Incidents.Domain;

namespace Incidents.Domain.Tests;

public class IncidentTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static Incident NewIncident() => Incident.Report("機台 A3 溫度過高", "超過 90 度", "reporter", T0);

    [Fact]
    public void Report_starts_as_Open_and_raises_created_event()
    {
        var incident = NewIncident();

        Assert.Equal(IncidentStatus.Open, incident.Status);
        var e = Assert.Single(incident.PendingEvents);
        Assert.Null(e.From);
        Assert.Equal(IncidentStatus.Open, e.To);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Report_rejects_empty_title(string? title)
    {
        Assert.Throws<DomainException>(() => Incident.Report(title!, "", "reporter", T0));
    }

    [Fact]
    public void Open_can_be_assigned()
    {
        var incident = NewIncident();

        incident.Assign("Alice", "lead", T0.AddMinutes(5));

        Assert.Equal(IncidentStatus.Assigned, incident.Status);
        Assert.Equal("Alice", incident.AssignedTo);
        Assert.Equal(T0.AddMinutes(5), incident.UpdatedAt);
    }

    [Fact]
    public void Assigned_can_be_resolved()
    {
        var incident = NewIncident();
        incident.Assign("Alice", "lead", T0);

        incident.Resolve("更換風扇", "lead", T0.AddHours(1));

        Assert.Equal(IncidentStatus.Resolved, incident.Status);
        Assert.Equal("更換風扇", incident.Resolution);
    }

    [Fact]
    public void Open_cannot_jump_straight_to_Resolved()
    {
        var incident = NewIncident();

        var ex = Assert.Throws<InvalidStatusTransitionException>(() => incident.Resolve("直接結案", "lead", T0));

        Assert.Equal(IncidentStatus.Open, ex.From);
        Assert.Equal(IncidentStatus.Resolved, ex.To);
        Assert.Equal(IncidentStatus.Open, incident.Status); // 狀態沒有被改掉
    }

    [Fact]
    public void Resolved_cannot_be_assigned_again()
    {
        var incident = NewIncident();
        incident.Assign("Alice", "lead", T0);
        incident.Resolve("ok", "lead", T0);

        Assert.Throws<InvalidStatusTransitionException>(() => incident.Assign("Amy", "lead", T0));
    }

    [Fact]
    public void Assigned_cannot_be_assigned_again()
    {
        var incident = NewIncident();
        incident.Assign("Alice", "lead", T0);

        Assert.Throws<InvalidStatusTransitionException>(() => incident.Assign("Amy", "lead", T0));
    }

    [Fact]
    public void Each_status_change_raises_one_event_in_order()
    {
        var incident = NewIncident();
        incident.Assign("Alice", "lead", T0);
        incident.Resolve("ok", "lead", T0);

        Assert.Collection(incident.PendingEvents,
            e => Assert.Equal((null, IncidentStatus.Open), (e.From, e.To)),
            e => Assert.Equal((IncidentStatus.Open, IncidentStatus.Assigned), (e.From, e.To)),
            e => Assert.Equal((IncidentStatus.Assigned, IncidentStatus.Resolved), (e.From, e.To)));
    }

    [Fact]
    public void Failed_transition_does_not_raise_event()
    {
        var incident = NewIncident();
        incident.ClearPendingEvents();

        Assert.Throws<InvalidStatusTransitionException>(() => incident.Resolve("x", "lead", T0));

        Assert.Empty(incident.PendingEvents);
    }

    [Fact]
    public void Text_longer_than_the_database_column_is_rejected()
    {
        var tooLong = new string('x', Incident.TextMaxLength + 1);

        Assert.Throws<DomainException>(() => Incident.Report(new string('x', Incident.TitleMaxLength + 1), "", "reporter", T0));
        Assert.Throws<DomainException>(() => Incident.Report("標題", tooLong, "reporter", T0));

        var incident = NewIncident();
        Assert.Throws<DomainException>(() => incident.Assign(new string('x', Incident.AssigneeMaxLength + 1), "lead", T0));
        incident.Assign("Alice", "lead", T0);
        Assert.Throws<DomainException>(() => incident.Resolve(tooLong, "lead", T0));
        Assert.Equal(IncidentStatus.Assigned, incident.Status);
    }

    [Fact]
    public void Every_change_records_who_made_it()
    {
        var incident = Incident.Report("EQ-A3 溫度過高", "", "設備監控 EQ-A3", T0);
        incident.Assign("Alice", "值班主管", T0);
        incident.Resolve("更換風扇", "alice@example.com", T0);

        Assert.Equal("設備監控 EQ-A3", incident.ReportedBy);
        Assert.Equal(["設備監控 EQ-A3", "值班主管", "alice@example.com"], incident.PendingEvents.Select(e => e.ChangedBy));
        Assert.Throws<DomainException>(() => Incident.Report("標題", "", " ", T0));
    }
}
