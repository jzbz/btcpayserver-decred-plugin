using System.Threading.Tasks;
using BTCPayServer.Plugins.Decred.Payments;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.Decred.Services;

public class DecredAccountAssignment
{
    public string AccountName { get; set; } = DecredPaymentPromptDetails.DefaultAccountName;
}

public interface IDecredAccountAssignmentStore
{
    Task<string?> GetAssignedAccountAsync(string storeId, string cryptoCode);
    Task SetAssignedAccountAsync(string storeId, string cryptoCode, string accountName);
}

public class StoreRepositoryDecredAccountAssignmentStore(StoreRepository storeRepository)
    : IDecredAccountAssignmentStore
{
    static string SettingName(string cryptoCode) =>
        $"DecredAssignedAccount:{cryptoCode.ToUpperInvariant()}";

    public async Task<string?> GetAssignedAccountAsync(string storeId, string cryptoCode)
    {
        var setting = await storeRepository.GetSettingAsync<DecredAccountAssignment>(
            storeId, SettingName(cryptoCode));
        return setting == null
            ? null
            : DecredPaymentPromptDetails.NormalizeAccountName(setting.AccountName);
    }

    public Task SetAssignedAccountAsync(string storeId, string cryptoCode, string accountName)
    {
        var normalized = DecredPaymentPromptDetails.NormalizeAccountName(accountName);
        return storeRepository.UpdateSetting(
            storeId,
            SettingName(cryptoCode),
            new DecredAccountAssignment { AccountName = normalized });
    }
}
