using System;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BPUtil.SimpleHttp.TLS
{
	/// <summary>
	/// Loads PFX files for use as a server certificate with SslStream.  Compiles against .NET Framework 4.5; uses newer runtime features when the process runs on a newer .NET Framework.
	/// </summary>
	public static class ServerCertificateLoader
	{
		/// <summary>
		/// <see cref="X509KeyStorageFlags"/>.EphemeralKeySet (.NET Framework 4.7.2+), which the .NET Framework 4.5 reference assemblies do not define.  Runtimes older than 4.7.2 reject it with an <see cref="ArgumentException"/>.
		/// </summary>
		internal const X509KeyStorageFlags EphemeralKeySet = (X509KeyStorageFlags)0x20;

#if !NETCOREAPP
		/// <summary>
		/// RSACertificateExtensions.GetRSAPrivateKey (.NET Framework 4.6+), or null on older runtimes.  Unlike <see cref="X509Certificate2.PrivateKey"/>, it can read keys stored in CNG.
		/// </summary>
		private static readonly MethodInfo getRsaPrivateKey = FindGetRsaPrivateKey();
#endif

		/// <summary>
		/// <para>Loads the certificate and private key from a PFX file for use as an SslStream server certificate.</para>
		/// <para>On Windows, <c>new X509Certificate2(path, password)</c> names the persisted private key after the PFX's friendlyName.  If a key with that name already exists (for example one left behind by an earlier import), the certificate is bound to that existing key instead of the key in the file, TLS handshakes are signed with the wrong key, and clients reject them ("bad signature").  On .NET Framework 4.7.2 or newer, this method loads the PFX without persisting its key, re-exports it with .NET's PKCS#12 writer (whose key is given a unique random name on import), and checks that the loaded private key belongs to the certificate.  On older runtimes it falls back to a plain load but still refuses a mismatched key.</para>
		/// </summary>
		/// <param name="pfxPath">Path to a .pfx file.</param>
		/// <param name="password">Password for the .pfx file, or null.</param>
		/// <returns>The certificate that has the private key.  Call Reset() on it (Dispose() on .NET 4.6+) when it is no longer used.</returns>
		/// <exception cref="CryptographicException">If the file has no certificate with a private key, or the loaded private key does not match the certificate.</exception>
		public static X509Certificate2 LoadPfx(string pfxPath, string password)
		{
			if (Platform.IsUnix())
				return LoadPkcs12(pfxPath, password, X509KeyStorageFlags.DefaultKeySet);

			X509Certificate2Collection all;
			try
			{
				// EphemeralKeySet: the key is held in memory only, never stored under a name, so it cannot be bound to an existing key.
				// Exportable: allows the encrypted PKCS#12 export below.  (Plaintext export, e.g. ExportParameters(true), is not allowed for this key.)
				all = LoadPkcs12Collection(pfxPath, password, EphemeralKeySet | X509KeyStorageFlags.Exportable);
			}
			catch (ArgumentException)
			{
				// .NET Framework older than 4.7.2: EphemeralKeySet is unavailable.
				X509Certificate2 plain = LoadPkcs12(pfxPath, password, X509KeyStorageFlags.DefaultKeySet);
				ThrowIfPrivateKeyMismatch(plain, pfxPath);
				return plain;
			}
			try
			{
				X509Certificate2 leaf = null;
				foreach (X509Certificate2 c in all)
				{
					if (c.HasPrivateKey)
					{
						leaf = c;
						break;
					}
				}
				if (leaf == null)
					throw new CryptographicException("The PFX file contains no certificate with a private key: " + pfxPath);

				string tempPassword = Guid.NewGuid().ToString("N");
				byte[] reexported = leaf.Export(X509ContentType.Pkcs12, tempPassword);
				// A persisted key is required: Schannel cannot use an ephemeral key for a server certificate.
				X509Certificate2 result = LoadPkcs12(reexported, tempPassword, X509KeyStorageFlags.DefaultKeySet);
				ThrowIfPrivateKeyMismatch(result, pfxPath);
				return result;
			}
			finally
			{
				foreach (X509Certificate2 c in all)
					c.Reset();
			}
		}

		/// <summary>
		/// Imports the certificates in a PFX file without persisting any private key (on .NET Framework 4.7.2+ on Windows), for callers that need only the certificates themselves, such as adding intermediate certificates to a store.  Call Reset() on each certificate when finished.
		/// </summary>
		/// <param name="pfxPath">Path to a .pfx file.</param>
		/// <param name="password">Password for the .pfx file, or null.</param>
		public static X509Certificate2Collection ImportCertificatesOnly(string pfxPath, string password)
		{
			if (!Platform.IsUnix())
			{
				try
				{
					return LoadPkcs12Collection(pfxPath, password, EphemeralKeySet);
				}
				catch (ArgumentException)
				{
					// .NET Framework older than 4.7.2: EphemeralKeySet is unavailable.
				}
			}
			return LoadPkcs12Collection(pfxPath, password, X509KeyStorageFlags.DefaultKeySet);
		}

		/// <summary>
		/// Imports the certificates in PFX file data without persisting any private key (on .NET Framework 4.7.2+ on Windows).  Call Reset() on each certificate when finished.
		/// </summary>
		/// <param name="pfxFileData">Contents of a .pfx file.</param>
		/// <param name="password">Password for the .pfx file, or null.</param>
		public static X509Certificate2Collection ImportCertificatesOnly(byte[] pfxFileData, string password)
		{
			if (!Platform.IsUnix())
			{
				try
				{
					return LoadPkcs12Collection(pfxFileData, password, EphemeralKeySet);
				}
				catch (ArgumentException)
				{
					// .NET Framework older than 4.7.2: EphemeralKeySet is unavailable.
				}
			}
			return LoadPkcs12Collection(pfxFileData, password, X509KeyStorageFlags.DefaultKeySet);
		}

		// PFX loading.  .NET 9 made loading certificates through the X509Certificate2 constructors and X509Certificate2Collection.Import
		// obsolete (SYSLIB0057) in favour of X509CertificateLoader, which does not exist in earlier versions.  BPUtil has no net9.0 build, so the switch is at .NET 10.

		private static X509Certificate2 LoadPkcs12(string pfxPath, string password, X509KeyStorageFlags flags)
		{
#if NET10_0_OR_GREATER
			return X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password, flags);
#else
			return new X509Certificate2(pfxPath, password, flags);
#endif
		}

		private static X509Certificate2 LoadPkcs12(byte[] pfxFileData, string password, X509KeyStorageFlags flags)
		{
#if NET10_0_OR_GREATER
			return X509CertificateLoader.LoadPkcs12(pfxFileData, password, flags);
#else
			return new X509Certificate2(pfxFileData, password, flags);
#endif
		}

		private static X509Certificate2Collection LoadPkcs12Collection(string pfxPath, string password, X509KeyStorageFlags flags)
		{
#if NET10_0_OR_GREATER
			return X509CertificateLoader.LoadPkcs12CollectionFromFile(pfxPath, password, flags);
#else
			X509Certificate2Collection col = new X509Certificate2Collection();
			col.Import(pfxPath, password, flags);
			return col;
#endif
		}

		private static X509Certificate2Collection LoadPkcs12Collection(byte[] pfxFileData, string password, X509KeyStorageFlags flags)
		{
#if NET10_0_OR_GREATER
			return X509CertificateLoader.LoadPkcs12Collection(pfxFileData, password, flags);
#else
			X509Certificate2Collection col = new X509Certificate2Collection();
			col.Import(pfxFileData, password, flags);
			return col;
#endif
		}

		/// <summary>
		/// Returns false if the certificate is an RSA certificate whose private key has a different public key (modulus and exponent) than the certificate.  Returns true for certificates this check cannot inspect (non-RSA keys).
		/// </summary>
		/// <param name="cert">A certificate with a private key.</param>
		public static bool PrivateKeyMatchesCertificate(X509Certificate2 cert)
		{
			if (cert.PublicKey.Oid.Value != "1.2.840.113549.1.1.1")
				return true; // Not RSA.  .NET Framework 4.5 has no API to inspect other key types here.
#if !NETCOREAPP
			using (AsymmetricAlgorithm privateKey = GetPrivateKey(cert))
			{
				RSA privateRsa = privateKey as RSA;
				if (privateRsa == null)
					return false;
				RSA publicRsa = (RSA)cert.PublicKey.Key;
				return PublicKeysEqual(privateRsa, publicRsa);
			}
#else
			using (RSA privateRsa = cert.GetRSAPrivateKey())
			using (RSA publicRsa = cert.GetRSAPublicKey())
			{
				if (privateRsa == null || publicRsa == null)
					return false;
				return PublicKeysEqual(privateRsa, publicRsa);
			}
#endif
		}

		private static bool PublicKeysEqual(RSA a, RSA b)
		{
			RSAParameters pa = a.ExportParameters(false);
			RSAParameters pb = b.ExportParameters(false);
			return BytesEqual(pa.Modulus, pb.Modulus) && BytesEqual(pa.Exponent, pb.Exponent);
		}

		private static void ThrowIfPrivateKeyMismatch(X509Certificate2 cert, string pfxPath)
		{
			if (!PrivateKeyMatchesCertificate(cert))
			{
				cert.Reset();
				throw new CryptographicException("The private key loaded from \"" + pfxPath + "\" does not match its certificate.  An existing key with the same name as the PFX file's key may have been used instead of the key in the file.");
			}
		}

#if !NETCOREAPP
		private static AsymmetricAlgorithm GetPrivateKey(X509Certificate2 cert)
		{
			if (getRsaPrivateKey != null)
				return (AsymmetricAlgorithm)getRsaPrivateKey.Invoke(null, new object[] { cert });
			return cert.PrivateKey;
		}

		private static MethodInfo FindGetRsaPrivateKey()
		{
			Type t = Type.GetType("System.Security.Cryptography.X509Certificates.RSACertificateExtensions, System.Core, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089", false);
			if (t == null)
				return null;
			return t.GetMethod("GetRSAPrivateKey", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(X509Certificate2) }, null);
		}
#endif

		private static bool BytesEqual(byte[] a, byte[] b)
		{
			if (a == null || b == null || a.Length != b.Length)
				return false;
			for (int i = 0; i < a.Length; i++)
			{
				if (a[i] != b[i])
					return false;
			}
			return true;
		}
	}
}
