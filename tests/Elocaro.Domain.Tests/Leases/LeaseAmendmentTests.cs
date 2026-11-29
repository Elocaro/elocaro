using Elocaro.Domain.Common;
using Elocaro.Domain.Leases;

namespace Elocaro.Domain.Tests.Leases;

public class LeaseAmendmentTests
{
    private static readonly DateOnly Day = new(2026, 7, 1);

    [Fact]
    public void Subject_and_description_are_trimmed_and_empty_description_becomes_null()
    {
        var amendment = new LeaseAmendment(Guid.CreateVersion7(), Day, "  Neue Miete  ", "   ");

        Assert.Equal("Neue Miete", amendment.Subject);
        Assert.Null(amendment.Description);
        Assert.Equal(Day, amendment.EffectiveOn);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Subject_is_required(string subject) =>
        Assert.Throws<RuleViolationException>(() => new LeaseAmendment(Guid.CreateVersion7(), Day, subject));

    [Fact]
    public void Too_long_subject_or_description_is_rejected()
    {
        Assert.Throws<RuleViolationException>(() => new LeaseAmendment(Guid.CreateVersion7(), Day, new string('a', LeaseAmendment.MaxSubjectLength + 1)));
        Assert.Throws<RuleViolationException>(() => new LeaseAmendment(Guid.CreateVersion7(), Day, "x", new string('a', LeaseAmendment.MaxDescriptionLength + 1)));
    }

    [Fact]
    public void Correct_replaces_the_details_with_the_same_rules()
    {
        var amendment = new LeaseAmendment(Guid.CreateVersion7(), Day, "Alt");

        amendment.Correct(Day.AddMonths(1), "Neu", "Text");

        Assert.Equal("Neu", amendment.Subject);
        Assert.Equal("Text", amendment.Description);
        Assert.Equal(Day.AddMonths(1), amendment.EffectiveOn);
        Assert.Throws<RuleViolationException>(() => amendment.Correct(Day, " ", null));
    }
}
