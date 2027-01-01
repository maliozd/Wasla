using System.Security.Cryptography;
using Wasla.Infrastructure.Security;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary>
/// The key that opens one order's status page (WAS-419): the order id with a signature over the restaurant and the order.
/// It cannot be guessed or made from an order id, and nothing has to be stored for it. Never log one.
/// </summary>
internal sealed class OwnChannelOrderKeys(byte[] key)
{
    private const string Purpose = "wasla/own-channel-order-status/v1";
    private const int IdLength = 16;
    private const int SignatureLength = 16;

    /// <summary>The key every process with the same master key derives.</summary>
    public static OwnChannelOrderKeys FromMasterKey() => new(AesSecretManager.DeriveKey(Purpose));

    public string Create(Guid tenantId, Guid orderId)
    {
        Span<byte> bytes = stackalloc byte[IdLength + SignatureLength];
        orderId.TryWriteBytes(bytes);
        Sign(tenantId, orderId, bytes[IdLength..]);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>The order the key belongs to, or null when it is not one of this restaurant's keys.</summary>
    public Guid? Read(Guid tenantId, string? text)
    {
        if (text is not { Length: (IdLength + SignatureLength) * 2 } || !text.All(char.IsAsciiHexDigit))
            return null;

        var bytes = Convert.FromHexString(text).AsSpan();
        var orderId = new Guid(bytes[..IdLength]);
        Span<byte> expected = stackalloc byte[SignatureLength];
        Sign(tenantId, orderId, expected);
        return CryptographicOperations.FixedTimeEquals(expected, bytes.Slice(IdLength, SignatureLength)) ? orderId : null;
    }

    private void Sign(Guid tenantId, Guid orderId, Span<byte> signature)
    {
        Span<byte> message = stackalloc byte[IdLength * 2];
        tenantId.TryWriteBytes(message);
        orderId.TryWriteBytes(message[IdLength..]);
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(key, message, hash);
        hash[..SignatureLength].CopyTo(signature);
    }
}
