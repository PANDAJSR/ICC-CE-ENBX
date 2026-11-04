using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ICC.CE.ENBX.Seewo.Services;
using ICC.CE.ENBX.Wps.Models;

namespace ICC.CE.ENBX.Wps.Services;

public sealed class WpsAccountStore
{
    private readonly string _path;
    private readonly List<WpsAccount> _accounts = new();
    public IReadOnlyList<WpsAccount> Accounts => _accounts.AsReadOnly();
    public string? ActiveAccountId { get; private set; }
    public WpsAccount? Current => _accounts.FirstOrDefault(a => a.AccountId == ActiveAccountId);
    public string? LoadError { get; }

    private sealed class Store
    {
        public List<WpsAccount> Accounts { get; set; } = new();
        public string? ActiveAccountId { get; set; }
    }

    public WpsAccountStore(string directory)
    {
        _path = Path.Combine(directory, "wps_accounts.dat");
        try
        {
            if (!File.Exists(_path)) return;
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(_path), null, DataProtectionScope.CurrentUser);
            var store = JsonSerializer.Deserialize<Store>(bytes) ?? throw new IOException("账号文件为空");
            _accounts.AddRange(store.Accounts);
            ActiveAccountId = store.ActiveAccountId;
        }
        catch { LoadError = "无法读取已保存的 WPS 账号，请检查本机账号文件。"; }
    }

    public void Save(WpsAccount account)
    {
        var previous = _accounts.FirstOrDefault(a => a.UserId == account.UserId);
        var index = previous == null ? -1 : _accounts.IndexOf(previous);
        var active = ActiveAccountId;
        if (previous != null) { account.AccountId = previous.AccountId; _accounts[index] = account; }
        else _accounts.Add(account);
        ActiveAccountId = account.AccountId;
        try { Persist(); }
        catch
        {
            if (previous != null) _accounts[index] = previous;
            else _accounts.Remove(account);
            ActiveAccountId = active;
            throw;
        }
    }

    public void Activate(WpsAccount account)
    {
        if (!_accounts.Contains(account)) throw new InvalidOperationException("WPS 账号不存在");
        var active = ActiveAccountId;
        ActiveAccountId = account.AccountId;
        try { Persist(); }
        catch { ActiveAccountId = active; throw; }
    }

    public void Remove(WpsAccount account)
    {
        var index = _accounts.IndexOf(account);
        if (index < 0) return;
        var active = ActiveAccountId;
        _accounts.RemoveAt(index);
        if (ActiveAccountId == account.AccountId) ActiveAccountId = null;
        try { Persist(); }
        catch { _accounts.Insert(index, account); ActiveAccountId = active; throw; }
    }

    private void Persist()
    {
        // Do not overwrite a store that this instance failed to decrypt.
        if (LoadError != null) throw new IOException(LoadError);
        SeewoAuthManager.WithHostWriteAccess(_path, () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Store { Accounts = _accounts, ActiveAccountId = ActiveAccountId });
            var encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllBytes(temporary, encrypted); File.Move(temporary, _path, true); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        });
    }
}
