using Elocaro.Domain.People;
using Elocaro.Domain.Properties;

namespace Elocaro.Domain.Tests.People;

public class LetterPartsTests
{
    private static readonly DateOnly Today = new(2026, 10, 28);

    [Fact]
    public void Address_block_uses_the_address_of_the_person()
    {
        var tenant = new Person("Schmidt", "Anna");
        tenant.SetAddress(new DateOnly(2020, 5, 1), "Altweg 1", "50667", "Köln");

        var rows = LetterParts.AddressRowsOf([tenant], "Wohnung 1", new Property("Haus", "Lindenweg 3", "50667", "Köln"), Today, null);

        Assert.Equal(["Anna Schmidt", "Altweg 1", "50667 Köln"], rows);
    }

    [Fact]
    public void Without_an_address_the_block_names_the_rented_property()
    {
        var tenant = new Person("Schmidt", "Anna");

        var rows = LetterParts.AddressRowsOf([tenant], "Wohnung 1", new Property("Haus", "Lindenweg 3", "50667", "Köln"), Today, null);

        Assert.Equal(["Anna Schmidt", "Wohnung 1", "Lindenweg 3", "50667 Köln"], rows);
    }

    [Fact]
    public void After_the_lease_ended_the_rented_property_is_no_substitute_address()
    {
        var tenant = new Person("Schmidt", "Anna");
        var house = new Property("Haus", "Lindenweg 3", "50667", "Köln");
        var ended = Today.AddDays(-1);

        Assert.Equal(["Anna Schmidt"], LetterParts.AddressRowsOf([tenant], "Wohnung 1", house, Today, ended));
        Assert.Equal(
            "Für Anna Schmidt ist keine Anschrift nach dem Auszug hinterlegt. Bitte unter Personen → Anna Schmidt die neue Anschrift eintragen.",
            LetterParts.MissingForwardingAddress([tenant], ended, Today));
    }

    [Fact]
    public void A_running_lease_or_a_new_address_needs_no_forwarding_address()
    {
        var tenant = new Person("Schmidt", "Anna");
        var house = new Property("Haus", "Lindenweg 3", "50667", "Köln");

        Assert.Null(LetterParts.MissingForwardingAddress([tenant], null, Today));
        Assert.Null(LetterParts.MissingForwardingAddress([tenant], Today, Today)); // still the last day of the lease
        Assert.Equal(["Anna Schmidt", "Wohnung 1", "Lindenweg 3", "50667 Köln"], LetterParts.AddressRowsOf([tenant], "Wohnung 1", house, Today, Today.AddDays(30)));

        tenant.SetAddress(Today.AddDays(-5), "Neuweg 2", "10115", "Berlin");
        Assert.Null(LetterParts.MissingForwardingAddress([tenant], Today.AddDays(-10), Today));
        Assert.Equal(["Anna Schmidt", "Neuweg 2", "10115 Berlin"], LetterParts.AddressRowsOf([tenant], "Wohnung 1", house, Today, Today.AddDays(-10)));
    }

    [Fact]
    public void More_than_three_names_are_shortened()
    {
        var people = Enumerable.Range(1, 5).Select(i => new Person("Mieter" + i)).ToList();

        var rows = LetterParts.AddressRowsOf(people, null, null, Today, null);

        Assert.Equal(["Mieter1", "Mieter2", "und weitere"], rows);
    }

    [Theory]
    [InlineData(Salutation.Mrs, "Sehr geehrte Frau Schmidt,")]
    [InlineData(Salutation.Mr, "Sehr geehrter Herr Schmidt,")]
    [InlineData(Salutation.None, "Sehr geehrte Damen und Herren,")]
    [InlineData(Salutation.Diverse, "Sehr geehrte Damen und Herren,")]
    public void A_single_person_is_addressed_by_salutation(Salutation salutation, string expected)
    {
        Assert.Equal(expected, LetterParts.SalutationOf([new Person("Schmidt") { Salutation = salutation }]));
    }

    [Fact]
    public void Several_people_or_a_company_get_the_neutral_salutation()
    {
        var a = new Person("Schmidt") { Salutation = Salutation.Mrs };
        var b = new Person("Weber") { Salutation = Salutation.Mr };

        Assert.Equal("Sehr geehrte Damen und Herren,", LetterParts.SalutationOf([a, b]));
        Assert.Equal("Sehr geehrte Damen und Herren,", LetterParts.SalutationOf([new Person("Firma") { Salutation = Salutation.Mr, Company = "Firma GmbH" }]));
    }
}
