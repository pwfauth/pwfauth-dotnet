using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PWFAuth
{
    internal static class ServerAuth
    {
        internal const string Production = "https://pwfauth.com";

        /// <summary>The only server the SDK talks to (1.5.1: no other origin, not even this computer).</summary>
        internal static void ValidateOrigin(string url)
        {
            if (url != null && url.TrimEnd('/') == Production) return;
            throw new PwfSecurityException("Only https://pwfauth.com is supported.");
        }

        internal static void ValidatePath(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) || path.IndexOfAny(new[] {'\\', '#', '\r', '\n'}) >= 0) throw new PwfSecurityException("Invalid API path.");
        }
        internal static string Nonce()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Hex(bytes);
        }
        private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        private static string Hash(byte[] bytes) { using (var hash = SHA256.Create()) return Hex(hash.ComputeHash(bytes)); }
        /// <summary>
        /// The text the server signs. PWF-REPLY-V2 (1.11.0) also binds the query string (without the "?"), the
        /// Authorization header and the app secret the request carried, each "" when it has none; version 1 builds
        /// PWF-REPLY-V1, the format up to 1.10.0
        /// </summary>
        internal static string Material(string nonce, string method, string path, byte[] request, int status, byte[] body,
            string query, string authorization, string appSecret, int version)
        {
            string code = status.ToString(CultureInfo.InvariantCulture);
            if (version == 1) return string.Join("\n", "PWF-REPLY-V1", nonce, method, path, Hash(request), code, Hash(body));
            return string.Join("\n", "PWF-REPLY-V2", nonce, method, path, Hash(Encoding.UTF8.GetBytes(query ?? "")),
                Hash(Encoding.UTF8.GetBytes(authorization ?? "")), Hash(Encoding.UTF8.GetBytes(appSecret ?? "")), Hash(request), code, Hash(body));
        }

        internal static void Verify(string nonce, string method, string path, byte[] request, int status, byte[] body, string signature,
            string query, string authorization, string appSecret, int version)
        {
            var material = Material(nonce, method, path, request, status, body, query, authorization, appSecret, version);
            try
            {
                using (var rsa = RSA.Create())
                {
                    rsa.ImportParameters(new RSAParameters { Modulus = Convert.FromBase64String("rJgpZLCvg6z08gEFN4l/x0FiSYQTsuff7bpb5BHFl7/263J0GOk4YCyt+kXftiURGN4J96KZ4ktAV2tgbu5pD0LrUa97YLOOkDYIepzbYeSgL8CMQIiDkP86XEp/q2wC7y8weqyRV4fUV8SFNZ3MgzwRI+aJxYyJGsPheK7Olq2HD5Dx+idjAz8PEbxLWqbNHnS2PdiZ34jC8darQqKIEW65oBeE6ihulLLDqn1miV8tiEjorROyaCE3oScHzyHB7ZPH2YWcW7vYjgk9ED93zy3/DrAwyfyWfK2jvb231OFI5+OWKR7XsErlOm3xgAwUkcN3kLxi5/tIbkq3bFOmOJEr0hWO/nmUmlyCnBA400xjwEUajXmwILugv5QlLkhKtK31upMTTA9XEloerHyCN4NUGx3+4NqNP07cFkTcH1PpinFRp/iVHLX6M2Zabd+V0rynn2X9STtWmRrKPMMBAGV+hS8RMg4oliIqmf8FKooQ3HGaL7EoV4n0wgzXG4v9"), Exponent = new byte[] {1, 0, 1} });
                    if (!rsa.VerifyData(Encoding.UTF8.GetBytes(material), Convert.FromBase64String(signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new CryptographicException();
                }
            }
            catch (Exception ex) when (ex is CryptographicException || ex is FormatException || ex is ArgumentException)
            { throw new PwfSecurityException("Missing or invalid server signature."); }
        }
    }
}
