namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>A message for the console: a code it translates, the English text, and the values the text names.</summary>
[method: System.Text.Json.Serialization.JsonConstructor]
public sealed record EditorMessage(string Code, string Text, Dictionary<string, string> Args)
{
    public EditorMessage(string code, string text, params (string Key, string Value)[] args)
        : this(code, text, args.ToDictionary(a => a.Key, a => a.Value)) { }
}

/// <summary>The buyer of an invoice made in Hive BDC, as the e-invoice needs it (BT-44, BT-50, BT-53, BT-52, BT-55).</summary>
public sealed class OwnBuyer
{
    public string Name { get; set; } = "";
    public string Street { get; set; } = "";
    public string Postcode { get; set; } = "";
    public string City { get; set; } = "";
    public string Country { get; set; } = "";

    /// <summary>How many recipient lines the name fills, so BT-44 takes the clerk's version of them.</summary>
    public int NameLines { get; set; } = 1;
}

/// <summary>A change to an issued invoice: who, when and why.</summary>
public sealed class OwnChange
{
    public int Issue { get; set; }
    public string By { get; set; } = "";
    public string At { get; set; } = "";
    public string Reason { get; set; } = "";

    /// <summary>The terms typed for an XRechnung made after the issue, for example BT-10; null for a change of the invoice.</summary>
    public Dictionary<string, string>? Added { get; set; }
}

/// <summary>
/// An invoice made in Hive BDC, not in P2Plus. It is a draft until it is issued: issuing takes the next number of its
/// company's range and keeps the PDF and the e-invoice. The positions, texts and totals are a <see cref="ReworkDraft"/>,
/// so it prints and checks like a reworked P2Plus invoice.
/// </summary>
public sealed class OwnInvoice
{
    public const int CurrentShape = 1;
    public const string Drafted = "draft";
    public const string Issued = "issued";

    /// <summary>The number a draft prints with: drafts have no number yet.</summary>
    public const string DraftNumber = "ENTWURF";

    public static readonly string[] Kinds = ["invoice", "prepayment", "correction"];

    public int Shape { get; set; } = CurrentShape;
    public string Id { get; set; } = "";
    public string Company { get; set; } = "";

    /// <summary>invoice, prepayment or correction, as P2Plus invoices are.</summary>
    public string Kind { get; set; } = "invoice";

    /// <summary>Empty until the invoice is issued.</summary>
    public string Number { get; set; } = "";
    public string Status { get; set; } = Drafted;

    /// <summary>The number an imported file gave this invoice; the issue takes it instead of the company's range.</summary>
    public string AssignedNumber { get; set; } = "";

    /// <summary>The Excel row the invoice comes from; null for one made by hand.</summary>
    public ImportOrigin? Import { get; set; }
    public string CustomerNo { get; set; } = "";
    public string ProjectNo { get; set; } = "";
    public OwnBuyer Buyer { get; set; } = new();

    /// <summary>The number and date of the invoice a correction corrects (BT-25, BT-26).</summary>
    public string CorrectedNumber { get; set; } = "";
    public DateOnly? CorrectedDate { get; set; }
    public ReworkDraft Draft { get; set; } = new();

    /// <summary>Save counter; a save with an older version is refused (two windows on one invoice).</summary>
    public long Version { get; set; }

    /// <summary>0 for a draft, 1 once issued, one more for every change after the issue.</summary>
    public int Issue { get; set; }
    public string CreatedBy { get; set; } = "";
    public string CreatedAt { get; set; } = "";

    /// <summary>The last save, issue or change, kept by the service; the creation when there was none. The name is empty where it was not kept yet.</summary>
    public string ModifiedBy { get; set; } = "";
    public string ModifiedAt { get; set; } = "";
    public string IssuedBy { get; set; } = "";
    public string IssuedAt { get; set; } = "";
    public List<OwnChange> Changes { get; set; } = [];

    public bool IsIssued => Status == Issued;

    /// <summary>The invoice as the print and the e-invoice read a P2Plus invoice.</summary>
    public InvoiceView View()
    {
        var t = Draft.Totals;
        return new InvoiceView
        {
            InvoiceNo = Number.Length > 0 ? Number : Id,
            NumberPrinted = Number.Length > 0 ? Number : DraftNumber,
            Kind = Kind,
            Date = Draft.Date,
            ProjectNo = ProjectNo,
            CustomerNo = CustomerNo,
            YourOrder = Draft.YourOrder,
            YourReference = Draft.YourReference,
            AcceptanceDate = Draft.AcceptanceDate,
            Net = t.RemainingNet,
            Vat = t.RemainingVat,
            Gross = t.RemainingGross,
            Subject = Draft.Subject,
            Recipient = Draft.Recipient,
            BuyerAddress = new AddressView(Buyer.Name, Buyer.Street, Buyer.Postcode, Buyer.City, Buyer.Country) { NameLines = Math.Max(1, Buyer.NameLines) },
            OnSite = Contact(Draft.OnSite),
            Contact = Contact(Draft.Contact),
            CorrectedInvoiceNo = CorrectedNumber,
            CorrectedInvoiceDate = CorrectedNumber.Length > 0 ? CorrectedDate : null,
        };
    }

    private static ContactView Contact(DraftContact? c) => new(c?.Name ?? "", c?.Phone ?? "", c?.Email ?? "");

    public static string TitleFor(string kind) => kind switch
    {
        "correction" => "Rechnungskorrektur",
        "prepayment" => "Anzahlungsrechnung",
        _ => "Rechnung",
    };

    /// <summary>Totals of an invoice made in Hive BDC: nothing is booked elsewhere, so the remaining amount is the booking.</summary>
    public static void Recalculate(ReworkDraft draft)
    {
        draft.Deductions = [];
        foreach (var p in draft.Positions) p.Source = ReworkEngine.Manual;
        ReworkEngine.Recalculate(draft, 0m);
        draft.Totals.BookedGross = draft.Totals.RemainingGross;
        draft.Totals.Difference = 0m;
        draft.Totals.Warning = null;
    }

    /// <summary>What stops the issue besides the print: the kind, the buyer, at least one position, unique position numbers.</summary>
    public List<EditorMessage> IssueProblems()
    {
        var problems = new List<EditorMessage>();
        if (!Kinds.Contains(Kind)) problems.Add(new("kindUnknown", $"Unknown kind '{Kind}': invoice, prepayment or correction.", ("kind", Kind)));
        if (Kind == "correction" && CorrectedNumber.Trim().Length == 0) problems.Add(new("correctionNeedsNumber", "A correction names the invoice it corrects."));
        if (Buyer.Name.Trim().Length == 0) problems.Add(new("buyerName", "The buyer's name is missing."));
        if (Buyer.Street.Trim().Length == 0 || Buyer.Postcode.Trim().Length == 0 || Buyer.City.Trim().Length == 0)
            problems.Add(new("buyerAddress", "The buyer's address (street, postcode, city) is missing."));
        if (Buyer.Country.Trim().Length != 2) problems.Add(new("buyerCountry", "The buyer's country is missing (two letters, such as DE)."));
        if (!Draft.Positions.Any(p => p.Included)) problems.Add(new("noPosition", "The invoice has no position."));
        if (Draft.Positions.Any(p => p.Included && p.VatRate == 0m))
        {
            if (Import is not null && Draft.VatCategory.Trim().Length == 0)
                problems.Add(new("vatCategoryMissing", "The VAT is 0 %, but the reason is missing; choose it before issuing."));
            if (InvoiceImport.IsReverseCharge(Draft) && Draft.BuyerVatId.Trim().Length == 0)
                problems.Add(new("buyerVatIdMissing", "Reverse charge needs the buyer's VAT ID; enter it before issuing."));
        }
        string vatId = InvoiceImport.Compact(Draft.BuyerVatId), printedVatId = InvoiceImport.VatId(Draft.BuyerVatNote);
        if (vatId.Length > 0 && printedVatId.Length > 0 && vatId != printedVatId)
            problems.Add(new("buyerVatNoteDiffers", $"The buyer's VAT ID is {vatId}, but the printed line says {printedVatId}; correct one of them.",
                ("vatId", vatId), ("printed", printedVatId)));
        if (Draft.PeriodEnd < Draft.PeriodStart)
            problems.Add(new("periodInvalid", "The service period ends before it starts."));
        problems.AddRange(PositionProblems(Draft));
        return problems;
    }

    public static List<EditorMessage> PositionProblems(ReworkDraft draft)
    {
        var problems = new List<EditorMessage>();
        foreach (var p in draft.Positions.Where(p => p.Description.Length > ReworkEngine.MaxDescription))
            problems.Add(new("positionTooLong", $"Position {p.Position}: the text is longer than {ReworkEngine.MaxDescription} characters.",
                ("position", $"{p.Position}"), ("max", $"{ReworkEngine.MaxDescription}")));
        foreach (var twice in draft.Positions.GroupBy(p => p.Position).Where(g => g.Count() > 1))
            problems.Add(new("positionTwice", $"Position number {twice.Key} is used twice.", ("position", $"{twice.Key}")));
        return problems;
    }
}