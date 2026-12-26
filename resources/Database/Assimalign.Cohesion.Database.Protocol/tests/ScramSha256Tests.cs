using System;
using System.Linq;
using System.Text;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Protocol.Tests;

/// <summary>
/// The messages and the calculations of a login with a password.
/// </summary>
public sealed class ScramSha256Tests
{
    private const string clientNonce = "fyko+d2lbbFgONRv9qkxdawL";
    private const string nonce = clientNonce + "3rfcNHYJY1ZVvWVs7jCe4Q==";
    private const string serverFirst = "r=" + nonce + ",s=AAECAwQFBgcICQoLDA0ODw==,i=600000";
    private const string clientFinal = "c=biws,r=" + nonce;
    private const string proof = "XOCLsu72HWLP7xOLbMYXRZ4IkAK/P1Md5P2Ky2e7ln8=";
    private const string signature = "ue0kSfakRz6JXDXeLVCO7ensqlRf8yDc1e8uGTQYZD8=";

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - The proofs of a password are those of RFC 7677 and of another implementation")]
    // The example of RFC 7677, section 3.
    [InlineData("pencil", "W22ZaJ0SNY7soEsUEjb6gQ==", 4096, "n=user,r=rOprNGfwEbeRWgbNEkqO",
        "r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0,s=W22ZaJ0SNY7soEsUEjb6gQ==,i=4096",
        "c=biws,r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0",
        "dHzbZapWIk4jUhN+Ute9ytag9zjfMHgsqmmiz7AndVQ=", "6rriTRBi23WpRR/wtup+mMhUZUn/dB5nLTJRsjl95G4=")]
    // Calculated with the hashlib and hmac modules of Python. The password has a letter of two
    // bytes and a character outside the basic plane.
    [InlineData("correct horse battery staple \u00e4\U0001F600", "AAECAwQFBgcICQoLDA0ODw==", 600_000, "n=,r=" + clientNonce,
        serverFirst, clientFinal, proof, signature)]
    public void Calculations_KnownExchange_ShouldGiveTheProofs(string password, string salt, int rounds,
        string first, string answer, string final, string clientProof, string serverProof)
    {
        // Arrange
        string conversation = ScramSha256.GetConversation(first, answer, final);

        // Act
        byte[] key = ScramSha256.DeriveKey(password, Convert.FromBase64String(salt), rounds);
        byte[] clientKey = ScramSha256.GetClientKey(key);
        byte[] storedKey = ScramSha256.GetStoredKey(clientKey);
        byte[] combined = ScramSha256.Combine(clientKey, storedKey, conversation);

        // Assert
        ScramSha256.AddProof(final, combined).ShouldBe($"{final},p={clientProof}");
        ScramSha256.Combine(combined, storedKey, conversation).ShouldBe(clientKey);
        ScramSha256.WriteServerFinal(ScramSha256.Sign(ScramSha256.GetServerKey(key), conversation)).ShouldBe($"v={serverProof}");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - Each message of a login is read as it was written")]
    public void Messages_OneExchange_ShouldRoundTrip()
    {
        // Arrange
        byte[] salt = [.. Enumerable.Range(0, 16).Select(number => (byte)number)];

        // Act
        bool isFirst = ScramSha256.TryReadClientFirst(Bytes(ScramSha256.Header + ScramSha256.WriteClientFirst(clientNonce)),
            out string header, out string first, out string readClientNonce);
        bool isAnswer = ScramSha256.TryReadServerFirst(Bytes(ScramSha256.WriteServerFirst(nonce, salt, ScramSha256.Rounds)), clientNonce,
            out string answer, out string readNonce, out byte[] readSalt, out int rounds);
        bool isFinal = ScramSha256.TryReadClientFinal(Bytes(ScramSha256.AddProof(ScramSha256.WriteClientFinal(header, nonce), Convert.FromBase64String(proof))),
            header, nonce, out string final, out byte[] readProof);
        bool isEnd = ScramSha256.TryReadServerFinal(Bytes(ScramSha256.WriteServerFinal(Convert.FromBase64String(signature))), out byte[] readSignature);

        // Assert
        (isFirst, isAnswer, isFinal, isEnd).ShouldBe((true, true, true, true));
        (header, first, readClientNonce).ShouldBe(("n,,", "n=,r=" + clientNonce, clientNonce));
        (answer, readNonce, rounds).ShouldBe((serverFirst, nonce, 600_000));
        readSalt.ShouldBe(salt);
        final.ShouldBe(clientFinal);
        readProof.ShouldBe(Convert.FromBase64String(proof));
        readSignature.ShouldBe(Convert.FromBase64String(signature));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - The client's first message may have a name, the header of an unused channel binding and extensions")]
    [InlineData("n,,n=,r=abc", "n,,", "n=,r=abc")]
    [InlineData("y,,n=,r=abc", "y,,", "n=,r=abc")]
    [InlineData("n,,n=user,r=abc", "n,,", "n=user,r=abc")]
    [InlineData("n,,n=a=2Cb\u00e4,r=abc", "n,,", "n=a=2Cb\u00e4,r=abc")]
    [InlineData("n,,n=,r=abc,x=1,Y=2=3", "n,,", "n=,r=abc,x=1,Y=2=3")]
    public void TryReadClientFirst_Valid_ShouldKeepTheText(string text, string header, string message)
    {
        // Act
        bool isRead = ScramSha256.TryReadClientFirst(Bytes(text), out string readHeader, out string readMessage, out string readNonce);

        // Assert
        isRead.ShouldBeTrue();
        (readHeader, readMessage, readNonce).ShouldBe((header, message, "abc"));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - A first message of the client with another identity, a channel binding or missing parts is malformed")]
    [InlineData("")]
    [InlineData("n,,")]
    [InlineData("n=,r=abc")]
    [InlineData("n,a=boss,n=,r=abc")]
    [InlineData("p=tls-exporter,,n=,r=abc")]
    [InlineData("N,,n=,r=abc")]
    [InlineData("n,,m=1,n=,r=abc")]
    [InlineData("n,,r=abc")]
    [InlineData("n,,r=abc,n=")]
    [InlineData("n,,n=")]
    [InlineData("n,,n=,")]
    [InlineData("n,,n=,r=")]
    [InlineData("n,,n=,r=a c")]
    [InlineData("n,,n=,r=a\u00e4c")]
    [InlineData("n,,n=,r=a\u007fc")]
    [InlineData("n,,n=,r=abc,")]
    [InlineData("n,,n=,r=abc,,x=1")]
    [InlineData("n,,n=,r=abc,m=1")]
    [InlineData("n,,n=,r=abc,x=")]
    [InlineData("n,,n=,r=abc,x")]
    [InlineData("n,,n=,r=abc,1=2")]
    [InlineData("n,,n=,r=abc,x=\0")]
    public void TryReadClientFirst_Invalid_ShouldReturnFalse(string text)
        => ScramSha256.TryReadClientFirst(Bytes(text), out _, out _, out _).ShouldBeFalse();

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - A login message is valid UTF-8 of at most 2,048 bytes")]
    public void TryRead_BytesThatAreNoMessage_ShouldReturnFalse()
    {
        // Arrange
        byte[] longest = Bytes("n,,n=,r=" + new string('a', 2040));

        // Act / Assert
        ScramSha256.TryReadClientFirst(longest, out _, out _, out _).ShouldBeTrue();
        ScramSha256.TryReadClientFirst([.. longest, (byte)'a'], out _, out _, out _).ShouldBeFalse();
        ScramSha256.TryReadClientFirst([.. "n,,n="u8, 0xC3, .. ",r=abc"u8], out _, out _, out _).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - The server's first message may have extensions behind the rounds")]
    [InlineData("r=abcd,s=AAE=,i=600000", 600_000)]
    [InlineData("r=abcd,s=AAE=,i=10000000,x=1", 10_000_000)]
    public void TryReadServerFirst_Valid_ShouldKeepTheText(string text, int rounds)
    {
        // Act
        bool isRead = ScramSha256.TryReadServerFirst(Bytes(text), "abc", out string message, out string readNonce, out byte[] salt, out int readRounds);

        // Assert
        isRead.ShouldBeTrue();
        (message, readNonce, readRounds).ShouldBe((text, "abcd", rounds));
        salt.ShouldBe([0, 1]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - A server's first message with another nonce, too few or too many rounds or missing parts is malformed")]
    [InlineData("")]
    [InlineData("r=abc,s=AAE=,i=600000")]
    [InlineData("r=abd,s=AAE=,i=600000")]
    [InlineData("r=ABCD,s=AAE=,i=600000")]
    [InlineData("r=zabc,s=AAE=,i=600000")]
    [InlineData("r=abc d,s=AAE=,i=600000")]
    [InlineData("m=1,r=abcd,s=AAE=,i=600000")]
    [InlineData("s=AAE=,r=abcd,i=600000")]
    [InlineData("r=abcd,i=600000")]
    [InlineData("r=abcd,s=,i=600000")]
    [InlineData("r=abcd,s=AAE,i=600000")]
    [InlineData("r=abcd,s=AA E=,i=600000")]
    [InlineData("r=abcd,s=AAF=,i=600000")]
    [InlineData("r=abcd,s=AAE=")]
    [InlineData("r=abcd,s=AAE=,i=")]
    [InlineData("r=abcd,s=AAE=,i=4096")]
    [InlineData("r=abcd,s=AAE=,i=599999")]
    [InlineData("r=abcd,s=AAE=,i=10000001")]
    [InlineData("r=abcd,s=AAE=,i=0600000")]
    [InlineData("r=abcd,s=AAE=,i=+600000")]
    [InlineData("r=abcd,s=AAE=,i=-600000")]
    [InlineData("r=abcd,s=AAE=,i=600000 ")]
    [InlineData("r=abcd,s=AAE=,i=600000\0")]
    [InlineData("r=abcd,s=AAE=,i=600,000")]
    [InlineData("r=abcd,s=AAE=,i=4295567296")]
    [InlineData("r=abcd,s=AAE=,i=600000,m=1")]
    public void TryReadServerFirst_Invalid_ShouldReturnFalse(string text)
        => ScramSha256.TryReadServerFirst(Bytes(text), "abc", out _, out _, out _, out _).ShouldBeFalse();

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - The client's last message repeats its header and may have extensions before the proof")]
    [InlineData("n,,", clientFinal)]
    [InlineData("n,,", clientFinal + ",x=1,p=2")]
    [InlineData("y,,", "c=eSws,r=" + nonce)]
    public void TryReadClientFinal_Valid_ShouldKeepTheText(string header, string message)
    {
        // Act
        bool isRead = ScramSha256.TryReadClientFinal(Bytes($"{message},p={proof}"), header, nonce, out string readMessage, out byte[] readProof);

        // Assert
        isRead.ShouldBeTrue();
        readMessage.ShouldBe(message);
        readProof.ShouldBe(Convert.FromBase64String(proof));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - A last message of the client that does not repeat the header and the nonce, or has no whole proof, is malformed")]
    [InlineData("")]
    [InlineData("p=" + proof)]
    [InlineData(clientFinal)]
    [InlineData(clientFinal + ",p=")]
    [InlineData(clientFinal + ",p=AAE=")]
    [InlineData(clientFinal + ",p=" + proof + "=")]
    [InlineData(clientFinal + ",p=" + proof + ",x=1")]
    [InlineData(clientFinal + ",p=XOCLsu72HWLP7xOLbMYXRZ4IkAK/P1Md5P2Ky2e7ln9=")]
    [InlineData(clientFinal + "x,p=" + proof)]
    [InlineData(clientFinal + "xy=1,p=" + proof)]
    [InlineData(clientFinal + ",m=1,p=" + proof)]
    [InlineData(clientFinal + ",,p=" + proof)]
    [InlineData("c=eSws,r=" + nonce + ",p=" + proof)]
    [InlineData("c=biws,r=" + clientNonce + ",p=" + proof)]
    [InlineData("r=" + nonce + ",c=biws,p=" + proof)]
    public void TryReadClientFinal_Invalid_ShouldReturnFalse(string text)
        => ScramSha256.TryReadClientFinal(Bytes(text), "n,,", nonce, out _, out _).ShouldBeFalse();

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - A last message of the server without a whole proof is malformed")]
    [InlineData("")]
    [InlineData("v=")]
    [InlineData("v=AAE=")]
    [InlineData("e=invalid-proof")]
    [InlineData("v=" + signature + ",")]
    [InlineData("v=" + signature + ",m=1")]
    [InlineData("x=1,v=" + signature)]
    public void TryReadServerFinal_Invalid_ShouldReturnFalse(string text)
        => ScramSha256.TryReadServerFinal(Bytes(text), out _).ShouldBeFalse();

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - Each nonce is new and has only characters that a message can carry")]
    public void CreateNonce_ManyTimes_ShouldNotRepeat()
    {
        // Act
        string[] nonces = [.. Enumerable.Range(0, 1000).Select(_ => ScramSha256.CreateNonce())];

        // Assert
        nonces.Distinct().Count().ShouldBe(1000);
        nonces.Count(value => value.Length == 24 && ScramSha256.TryReadClientFirst(Bytes("n,,n=,r=" + value), out _, out _, out _)).ShouldBe(1000);
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
}
