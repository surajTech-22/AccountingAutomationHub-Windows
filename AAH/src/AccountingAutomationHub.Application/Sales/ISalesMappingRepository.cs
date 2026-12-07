namespace AccountingAutomationHub.Application.Sales;

public sealed class SalesMappingProfile
{
    public string HeaderSignature { get; init; } = string.Empty;
    public string SheetName { get; init; } = string.Empty;
    public int HeaderRow { get; init; }
    public int DataStartRow { get; init; }
    public string GstTreatment { get; init; } = "AUTO";
    public string TaxColumnMode { get; init; } = "SINGLE";
    public IReadOnlyDictionary<string, string> Mapping { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

public interface ISalesMappingRepository
{
    void Initialize();
    IReadOnlyDictionary<string, string>? Get(long clientId, string financialYear, string headerSignature);
    void Save(long clientId, string financialYear, string headerSignature, IReadOnlyDictionary<string, string> mapping, string gstTreatment, string taxColumnMode);
    void Delete(long clientId, string financialYear, string headerSignature);
    (string GstTreatment,string TaxColumnMode) GetOptions(long clientId,string financialYear,string headerSignature);
    SalesMappingProfile? GetProfile(long clientId, string financialYear, string headerSignature);
    IReadOnlyList<SalesMappingProfile> GetAllProfiles(long clientId, string financialYear);
    IReadOnlyList<SalesMappingProfile> GetReusableProfiles(long clientId, string financialYear);
    void SaveProfile(long clientId, string financialYear, SalesMappingProfile profile);
}
