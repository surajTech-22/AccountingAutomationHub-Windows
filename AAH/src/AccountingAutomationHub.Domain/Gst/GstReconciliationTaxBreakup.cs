namespace AccountingAutomationHub.Domain.Gst;

public sealed class GstTaxHeadAmounts
{
    public decimal Igst { get; set; }
    public decimal Cgst { get; set; }
    public decimal Sgst { get; set; }
    public decimal Cess { get; set; }

    public decimal ThreeHeadTotal => Igst + Cgst + Sgst;
    public decimal Total => Igst + Cgst + Sgst + Cess;
    public bool HasAny => Igst != 0m || Cgst != 0m || Sgst != 0m || Cess != 0m;
    public bool HasCess => Cess != 0m;

    public static GstTaxHeadAmounts Create(decimal igst, decimal cgst, decimal sgst, decimal cess = 0m) =>
        new()
        {
            Igst = decimal.Round(igst, 2, MidpointRounding.AwayFromZero),
            Cgst = decimal.Round(cgst, 2, MidpointRounding.AwayFromZero),
            Sgst = decimal.Round(sgst, 2, MidpointRounding.AwayFromZero),
            Cess = decimal.Round(cess, 2, MidpointRounding.AwayFromZero)
        };

    public static GstTaxHeadAmounts Add(GstTaxHeadAmounts left, GstTaxHeadAmounts right) =>
        Create(
            left.Igst + right.Igst,
            left.Cgst + right.Cgst,
            left.Sgst + right.Sgst,
            left.Cess + right.Cess);

    public static GstTaxHeadAmounts Subtract(GstTaxHeadAmounts left, GstTaxHeadAmounts right) =>
        Create(
            left.Igst - right.Igst,
            left.Cgst - right.Cgst,
            left.Sgst - right.Sgst,
            left.Cess - right.Cess);
}

public sealed class GstReconciliationTaxBreakup
{
    public bool IsPopulated { get; set; }

    // Normal outward tax (GSTR-3B Table 3.1(a) vs Books Journal output)
    public GstTaxHeadAmounts BooksOutput { get; set; } = new();
    public GstTaxHeadAmounts PortalOutput { get; set; } = new();

    // Reverse charge liability GST (GSTR-3B Table 3.1(d) vs Purchase RCM)
    public GstTaxHeadAmounts BooksRcmLiability { get; set; } = new();
    public GstTaxHeadAmounts PortalRcmGst { get; set; } = new();

    // Input tax credit (GSTR-3B Table 4(C) vs Books Journal ITC = Normal + RCM Claimed)
    public GstTaxHeadAmounts BooksNormalItc { get; set; } = new();
    public GstTaxHeadAmounts BooksRcmClaimedItc { get; set; } = new();
    public GstTaxHeadAmounts BooksItc { get; set; } = new();
    public GstTaxHeadAmounts PortalItc { get; set; } = new();

    // Period net position (ITC - Output - RCM)
    public GstTaxHeadAmounts BooksPeriodNet { get; set; } = new();
    public GstTaxHeadAmounts PortalNet { get; set; } = new();

    // Electronic Credit & Cash Ledgers (Closing balances)
    public GstTaxHeadAmounts CreditLedgerClosing { get; set; } = new();
    public GstTaxHeadAmounts CashLedgerClosing { get; set; } = new();
    public GstTaxHeadAmounts PortalLedgerClosing { get; set; } = new();

    // GSTR-3B Table 6.1 Payment / Utilisation by tax head
    public GstTaxHeadAmounts TaxPayable { get; set; } = new();
    public GstTaxHeadAmounts ItcUsed { get; set; } = new();
    public GstTaxHeadAmounts CashPaid { get; set; } = new();
    public GstTaxHeadAmounts Interest { get; set; } = new();
    public GstTaxHeadAmounts LateFee { get; set; } = new();
    public GstTaxHeadAmounts RcmCash { get; set; } = new();
    public GstTaxHeadAmounts OffsetTotal { get; set; } = new();
    public GstTaxHeadAmounts PaymentDifference { get; set; } = new();
}
