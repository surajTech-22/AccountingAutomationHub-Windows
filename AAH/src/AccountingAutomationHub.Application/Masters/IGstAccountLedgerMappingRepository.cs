using AccountingAutomationHub.Domain.Masters;

namespace AccountingAutomationHub.Application.Masters;

public interface IGstAccountLedgerMappingRepository
{
    void Initialize();
    GstAccountLedgerMappingProfile GetProfile(long clientId, string financialYear, string module);
    void SaveProfile(long clientId, string financialYear, GstAccountLedgerMappingProfile profile);
    void ClearProfile(long clientId, string financialYear, string module);
}
