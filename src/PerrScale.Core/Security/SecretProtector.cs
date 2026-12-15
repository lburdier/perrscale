using System.Security.Cryptography;
using System.Text;

namespace PerrScale.Core.Security;

public interface ISecretProtector
{
    byte[] Protect(byte[] clear);
    byte[] Unprotect(byte[] sealedData);
}

/// <summary>Chiffrement au repos par DPAPI : lié au compte Windows (mode portable) ou à la machine (service).</summary>
public sealed class DpapiProtector(bool machineScope) : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("PerrScale.Secrets.v1");
    private DataProtectionScope Scope => machineScope ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser;

    public byte[] Protect(byte[] clear) => ProtectedData.Protect(clear, Entropy, Scope);
    public byte[] Unprotect(byte[] sealedData) => ProtectedData.Unprotect(sealedData, Entropy, Scope);
}

/// <summary>Réservé aux tests : ne protège rien.</summary>
public sealed class PlainProtector : ISecretProtector
{
    public byte[] Protect(byte[] clear) => (byte[])clear.Clone();
    public byte[] Unprotect(byte[] sealedData) => (byte[])sealedData.Clone();
}
