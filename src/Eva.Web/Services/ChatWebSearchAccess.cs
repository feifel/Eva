using System.Security.Cryptography;
using System.Text;

namespace Eva.Web.Services;

/// <summary>Per-run credential shared only between the interactive server and the local chat endpoint.</summary>
public sealed class ChatWebSearchAccess(Uri origin)
{
    public const string Header = "X-Eva-Web-Search";
    private readonly string _credential = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public Uri Origin { get; } = origin;

    public void Authorize(HttpRequestMessage request) => request.Headers.Add(Header, _credential);

    public bool Allows(string? value) => value?.Length == _credential.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value), Encoding.UTF8.GetBytes(_credential));
}
