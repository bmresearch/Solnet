# Managed ML-DSA-44

Solnet maintains a source port of seven files from [CryptoHives Foundation, revision 3f104b38](https://github.com/CryptoHives/Foundation/tree/3f104b38d30b727f51cc97d9b6891bba159a5c33/src/Security/Cryptography/Dsa) under the [MIT license](LICENSE-MIT.txt). The original copyright and SPDX headers are retained. No CryptoHives assembly, package or service is used.

The port consists of Encode.cs, MLDsaCore.cs, MLDsaParams.cs, Ntt.cs, Poly.cs, PolyVec.cs and Sampling.cs. Local adaptations isolate the namespace, restrict the parameter set to ML-DSA-44, use bounds-checked indexing, remove framework-specific performance attributes and use .NET memory clearing. Compare against the pinned revision when applying upstream fixes.

MlDsa44Key.cs is Solnet's adapter for native and managed operations. MlDsaShake.cs implements the internal FIPS 202 SHAKE streams so no native SHA-3 provider is required. The public API exposes pure FIPS 204 signing with the Solana address context and fresh randomness. Fixed randomness is used only for the internal consistency check and test vectors.

The managed port has not been independently audited. Correctness tests do not establish side-channel resistance or module certification.
