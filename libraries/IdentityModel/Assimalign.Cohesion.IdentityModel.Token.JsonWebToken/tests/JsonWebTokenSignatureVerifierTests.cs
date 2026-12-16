using System;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

using Shouldly;

using Xunit;

namespace Assimalign.Cohesion.IdentityModel.Token.JsonWebToken.Tests;

/// <summary>
/// Tests key selection and signature verification for HMAC, RSA, and ECDSA tokens.
/// </summary>
public sealed class JsonWebTokenSignatureVerifierTests
{
    /// <summary>
    /// Checks that each concrete verifier restricts the algorithms and key identifiers it accepts.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [IdentityModel.Token.JsonWebToken] - CanVerify: Each verifier selects by algorithm and key identifier")]
    public void CanVerify_WithDifferentKeyFamilies_ShouldMatchAlgorithmAndKeyId()
    {
        // Arrange
        using RSA rsa = RSA.Create(2048);
        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        // Act
        IJsonWebTokenSignatureVerifier hmacVerifier = HmacJsonWebTokenSignatureVerifier.Create(new byte[32], "hmac");
        IJsonWebTokenSignatureVerifier rsaVerifier = RsaJsonWebTokenSignatureVerifier.Create(rsa, "rsa");
        IJsonWebTokenSignatureVerifier ecdsaVerifier = EcdsaJsonWebTokenSignatureVerifier.Create(ecdsa, "ec");

        // Assert
        hmacVerifier.CanVerify(JoseAlgorithms.HS256, "hmac").ShouldBeTrue();
        hmacVerifier.CanVerify(JoseAlgorithms.HS256, "HMAC").ShouldBeFalse();
        hmacVerifier.CanVerify(JoseAlgorithms.HS256, null).ShouldBeFalse();
        rsaVerifier.CanVerify(JoseAlgorithms.RS256, "rsa").ShouldBeTrue();
        rsaVerifier.CanVerify(JoseAlgorithms.HS256, "rsa").ShouldBeFalse();
        ecdsaVerifier.CanVerify(JoseAlgorithms.ES256, "ec").ShouldBeTrue();
        ecdsaVerifier.CanVerify(JoseAlgorithms.ES256, "wrong-key").ShouldBeFalse();
    }

    /// <summary>
    /// Checks that HMAC verification uses the copied secret and the exact compact signing input.
    /// </summary>
    /// <param name="compact">A compact JWS signed with 64 bytes of 0x42 using Python's hmac.digest.</param>
    [Theory(DisplayName = "Cohesion Test [IdentityModel.Token.JsonWebToken] - Verify: HMAC accepts only the original input and full signature")]
    [InlineData("eyJhbGciOiJIUzI1NiIsImtpZCI6ImtleS0xIn0.e30.aUJlfVFgS4auHHO07yBjmV3VXhjefQfdTMph8CAp6NY")]
    [InlineData("eyJhbGciOiJIUzM4NCIsImtpZCI6ImtleS0xIn0.e30.c9fF3QIwjl05pSVmNGXxi9N_Vbllpvy6j4ainkh5B2zc0hD0h-PTlXS5bjIDGNMz")]
    [InlineData("eyJhbGciOiJIUzUxMiIsImtpZCI6ImtleS0xIn0.e30.vztvmHWHR3AdIpN19uoRnDC6lmF06nqmNTy4RzTY-TCyQFUOr6zsaA0dZ_bxk3pf9TiZjo2gNoMAlWPNHLSoWQ")]
    public void Verify_WhenCallerClearsHmacKey_ShouldVerifyOnlyOriginalToken(string compact)
    {
        // Arrange
        JsonWebToken token = JsonWebToken.Parse(compact);
        string algorithm = token.Algorithm!;
        byte[] input = Encoding.ASCII.GetBytes(token.SigningInput!);
        byte[] signature = Base64Url.DecodeFromChars(token.Parts!.Signature);
        byte[] key = new byte[64];
        key.AsSpan().Fill(0x42);
        IJsonWebTokenSignatureVerifier verifier = HmacJsonWebTokenSignatureVerifier.Create(key, "key-1");
        CryptographicOperations.ZeroMemory(key);

        // Act
        bool verified = verifier.CanVerify(algorithm, token.Header.KeyId) && verifier.Verify(algorithm, input, signature);

        // Assert
        verified.ShouldBeTrue();
        verifier.Verify(algorithm, input.AsSpan(1), signature).ShouldBeFalse();
        verifier.Verify(algorithm, input, signature.AsSpan(1)).ShouldBeFalse();
        signature[0] ^= 1;
        verifier.Verify(algorithm, input, signature).ShouldBeFalse();
    }

    /// <summary>
    /// Checks that omitting a key identifier leaves the HMAC algorithm restriction in force.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [IdentityModel.Token.JsonWebToken] - CanVerify: HMAC without a configured kid accepts any identifier and only HS algorithms")]
    public void CanVerify_WithoutConfiguredHmacKeyId_ShouldAllowAnyKeyIdForHmacOnly()
    {
        // Arrange
        byte[] key = new byte[32];
        byte[] signature = HMACSHA256.HashData(key, "header.payload"u8);

        // Act
        HmacJsonWebTokenSignatureVerifier verifier = HmacJsonWebTokenSignatureVerifier.Create(key);

        // Assert
        verifier.CanVerify(JoseAlgorithms.HS256, null).ShouldBeTrue();
        verifier.CanVerify(JoseAlgorithms.HS256, "other").ShouldBeTrue();
        verifier.CanVerify(JoseAlgorithms.RS256, null).ShouldBeFalse();
        verifier.Verify(JoseAlgorithms.RS256, "header.payload"u8, signature).ShouldBeFalse();
        verifier.Verify(JoseAlgorithms.None, "header.payload"u8, []).ShouldBeFalse();
    }

    /// <summary>
    /// Checks that an HMAC verifier requires a nonempty secret at creation.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [IdentityModel.Token.JsonWebToken] - Create: A null or empty HMAC key is rejected")]
    public void Create_WithNullOrEmptyHmacKey_ShouldThrow()
    {
        // Act + Assert
        Should.Throw<ArgumentNullException>(() => HmacJsonWebTokenSignatureVerifier.Create(null!)).ParamName.ShouldBe("key");
        Should.Throw<ArgumentException>(() => HmacJsonWebTokenSignatureVerifier.Create([])).ParamName.ShouldBe("key");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityModel.Token.JsonWebToken] - Verify: RS256 signature round-trips with a public key")]
    public void Verify_WhenRs256SignatureIsValid_ShouldReturnTrue()
    {
        // Arrange
        using RSA privateKey = RSA.Create(2048);
        using RSA publicKey = RSA.Create();
        publicKey.ImportParameters(privateKey.ExportParameters(includePrivateParameters: false));
        string header = Encode("{\"alg\":\"RS256\",\"kid\":\"rsa-key-1\"}");
        string payload = Encode("{\"iss\":\"issuer\",\"aud\":\"resource\"}");
        string signingInputText = string.Concat(header, ".", payload);
        byte[] signingInput = Encoding.ASCII.GetBytes(signingInputText);
        byte[] signature = privateKey.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        JsonWebToken token = JsonWebToken.Parse(
            string.Concat(signingInputText, ".", Base64Url.EncodeToString(signature)));
        RsaJsonWebTokenSignatureVerifier verifier = RsaJsonWebTokenSignatureVerifier.Create(publicKey, "rsa-key-1");

        // Act
        bool verified = verifier.CanVerify(token.Algorithm!, token.Header.KeyId) &&
            verifier.Verify(token.Algorithm!, signingInput, signature);

        // Assert
        verified.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityModel.Token.JsonWebToken] - CanVerify: ECDSA algorithm must match the named curve")]
    public void CanVerify_WhenEcdsaAlgorithmDoesNotMatchNamedCurve_ShouldReturnFalse()
    {
        // Arrange
        using ECDsa p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        EcdsaJsonWebTokenSignatureVerifier verifier = EcdsaJsonWebTokenSignatureVerifier.Create(p256);

        // Act
        bool canVerify = verifier.CanVerify(JoseAlgorithms.ES384, keyId: null);

        // Assert
        canVerify.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityModel.Token.JsonWebToken] - CreateEcdsa: A non-JOSE curve is rejected")]
    public void CreateEcdsa_WhenCurveIsSecp256K1_ShouldThrow()
    {
        // Arrange
        ECDsa publicKey;
        try
        {
            publicKey = ECDsa.Create(ECCurve.CreateFromFriendlyName("secp256k1"));
        }
        catch (PlatformNotSupportedException)
        {
            // macOS (Apple CryptoKit) cannot generate secp256k1 keys, so the rejection path cannot be
            // reached there; Windows and Linux legs exercise it. xUnit v2 has no dynamic skip.
            return;
        }
        using ECDsa _ = publicKey;

        // Act
        Action create = () => EcdsaJsonWebTokenSignatureVerifier.Create(publicKey);

        // Assert
        Should.Throw<ArgumentException>(create);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityModel.Token.JsonWebToken] - Verify: A malformed ES256 signature length is rejected")]
    public void Verify_WhenEs256SignatureLengthIsMalformed_ShouldReturnFalse()
    {
        // Arrange
        using ECDsa p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        EcdsaJsonWebTokenSignatureVerifier verifier = EcdsaJsonWebTokenSignatureVerifier.Create(p256);
        byte[] signingInput = Encoding.ASCII.GetBytes("eyJhbGciOiJFUzI1NiJ9.e30");
        var malformedSignature = new byte[63];

        // Act
        bool verified = verifier.Verify(JoseAlgorithms.ES256, signingInput, malformedSignature);

        // Assert
        verified.ShouldBeFalse();
    }

    private static string Encode(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
}
