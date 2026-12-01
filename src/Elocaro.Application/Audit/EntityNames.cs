namespace Elocaro.Application.Audit;

/// <summary>German names of the entity types for the activity list and the reasons of the undo (the audit log works with class names).</summary>
public static class EntityNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["Property"] = "Objekt",
        ["PropertyArea"] = "Objektfläche",
        ["PropertyOwner"] = "Eigentümer",
        ["PropertyLandlord"] = "Vermieter des Objekts",
        ["PropertyAsset"] = "Ausstattung des Objekts",
        ["PropertyCost"] = "Objektkosten",
        ["PropertyAcquisition"] = "Anschaffung",
        ["PropertyAssignment"] = "Objektzuweisung",
        ["Unit"] = "Einheit",
        ["UnitArea"] = "Einheitenfläche",
        ["UnitPhoto"] = "Foto der Einheit",
        ["Room"] = "Zimmer",
        ["RoomArea"] = "Zimmerfläche",
        ["Person"] = "Person",
        ["PersonAddress"] = "Anschrift",
        ["Lease"] = "Vertrag",
        ["LeaseParty"] = "Vertragspartei",
        ["LeaseRoom"] = "Zimmer im Vertrag",
        ["LeaseContract"] = "Vertragsdokument",
        ["RentComponent"] = "Mietbestandteil",
        ["RentStep"] = "Mietstaffel",
        ["RentIncrease"] = "Mieterhöhung",
        ["RentReduction"] = "Mietminderung",
        ["OccupantCount"] = "Personenanzahl",
        ["Meter"] = "Zähler",
        ["MeterTerm"] = "Rechenzähler-Bestandteil",
        ["MeterReading"] = "Zählerstand",
        ["Charge"] = "Forderung",
        ["Payment"] = "Zahlung",
        ["Transaction"] = "Bankumsatz",
        ["TransactionAssignment"] = "Umsatzzuordnung",
        ["DepositEntry"] = "Kautionsbuchung",
        ["Dunning"] = "Mahnung",
        ["BillingStatement"] = "Nebenkostenabrechnung",
        ["Receipt"] = "Beleg",
        ["Document"] = "Dokument",
        ["Loan"] = "Darlehen",
        ["Ticket"] = "Meldung",
        ["TicketComment"] = "Kommentar zur Meldung",
        ["Notice"] = "Aushang",
        ["MessageThread"] = "Unterhaltung",
        ["Message"] = "Nachricht",
        ["SupplyContract"] = "Versorgungsvertrag",
        ["HeatingSettings"] = "Heizkosten-Einstellungen",
        ["Prospect"] = "Interessent",
        ["OutgoingMail"] = "E-Mail",
        ["BankAccount"] = "Bankkonto",
        ["LandlordProfile"] = "Vermieterprofil",
        ["DocumentTemplate"] = "Vorlage",
        ["ApplicationUser"] = "Benutzerkonto",
    };

    /// <summary>The German name of the type, or the class name if none is known.</summary>
    public static string Of(string entityType) => Names.GetValueOrDefault(entityType, entityType);
}
