using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AccountingAutomationHub.Domain.Banking;

public sealed class BankTransactionRecord : INotifyPropertyChanged
{
    private string _bankAccountName = string.Empty;
    private string _mode = string.Empty;
    private string _ledgerName = string.Empty;
    private string _mappingStatus = "Mapping Required";
    private string _recordStatus = "Active";

    public event PropertyChangedEventHandler? PropertyChanged;

    public long Id { get; set; }
    public long ClientId { get; set; }
    public string FinancialYear { get; set; } = string.Empty;
    public long StatementId { get; set; }
    public long BankAccountId { get; set; }
    public string BankAccountName
    {
        get => _bankAccountName;
        set => SetField(ref _bankAccountName, value ?? string.Empty);
    }
    public DateTime TransactionDate { get; set; }
    public DateTime? ValueDate { get; set; }
    public string Narration { get; set; } = string.Empty;
    public string NormalizedNarration { get; set; } = string.Empty;
    public string ReferenceNumber { get; set; } = string.Empty;
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal? RunningBalance { get; set; }
    // SOURCE/MANUAL are independent evidence; CALCULATED is display-only and must never
    // be promoted into statement balance authority on a later restart.
    public string RunningBalanceSource { get; set; } = string.Empty;
    public string Mode
    {
        get => _mode;
        set => SetField(ref _mode, value ?? string.Empty);
    }
    public string LedgerName
    {
        get => _ledgerName;
        set => SetField(ref _ledgerName, value ?? string.Empty);
    }
    public string MappingStatus
    {
        get => _mappingStatus;
        set => SetField(ref _mappingStatus, value ?? string.Empty);
    }
    public string TransactionId { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public string RecordStatus
    {
        get => _recordStatus;
        set => SetField(ref _recordStatus, value ?? string.Empty);
    }
    public string MatchId { get; set; } = string.Empty;
    public long? MatchedTransactionId { get; set; }
    public string SourceFile { get; set; } = string.Empty;
    public string SourceSheet { get; set; } = string.Empty;
    public int SourceRow { get; set; }
    public DateTime ImportedUtc { get; set; }

    public decimal Amount => Debit > 0 ? Debit : Credit;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
