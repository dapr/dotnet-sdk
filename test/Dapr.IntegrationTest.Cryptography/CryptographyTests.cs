// ------------------------------------------------------------------------
// Copyright 2025 The Dapr Authors
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//     http://www.apache.org/licenses/LICENSE-2.0
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
// ------------------------------------------------------------------------

#pragma warning disable DAPR_CRYPTOGRAPHY

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Dapr.Cryptography.Encryption;
using Dapr.Cryptography.Encryption.Extensions;
using Dapr.Cryptography.Encryption.Models;
using Dapr.Testcontainers;
using Dapr.Testcontainers.Common;
using Dapr.Testcontainers.Harnesses;
using Dapr.Testcontainers.Xunit.Attributes;
using Grpc.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dapr.IntegrationTest.Cryptography;

public sealed class CryptographyTests
{
    private const string KeyName = "rsa-private-key.pem";
    private const string ComponentName = Constants.DaprComponentNames.CryptographyComponentName;

    /// <summary>
    /// Copies the bundled PEM key into a <c>keys/</c> subdirectory of the components directory
    /// (which is bind-mounted into the Daprd container at <c>/components</c>) and returns the
    /// in-container path that the local-storage crypto component should use.
    /// </summary>
    private static string PrepareKeys(string componentsDir)
    {
        var keysDir = Path.Combine(componentsDir, "keys");
        Directory.CreateDirectory(keysDir);
        var sourceKey = Path.Combine(AppContext.BaseDirectory, "keys", KeyName);
        File.Copy(sourceKey, Path.Combine(keysDir, KeyName));
        return "/components/keys";
    }

    /// <summary>
    /// Writes a new hybrid KEM private key next to the RSA key and returns its name. The local-storage
    /// component reads it as a PEM block labelled with the algorithm name followed by "PRIVATE KEY",
    /// holding a random 32-byte seed.
    /// </summary>
    private static string WriteKemKey(string componentsDir, string algorithmName)
    {
        var keyName = $"{algorithmName.ToLowerInvariant()}.pem";
        var pem = PemEncoding.WriteString($"{algorithmName} PRIVATE KEY", RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(componentsDir, "keys", keyName), pem);
        return keyName;
    }

    [MinimumDaprRuntimeTheory("1.19.4")]
    [InlineData(KeyWrapAlgorithm.MLKem768X25519, "MLKEM768-X25519")]
    [InlineData(KeyWrapAlgorithm.MLKem1024P384, "MLKEM1024-P384")]
    public async Task ShouldEncryptAndDecryptWithHybridKeyWrap(KeyWrapAlgorithm algorithm, string algorithmName)
    {
        var componentsDir = TestDirectoryManager.CreateTestDirectory("crypto-components");
        var containerKeyPath = PrepareKeys(componentsDir);
        var kemKeyName = WriteKemKey(componentsDir, algorithmName);
        const string plaintext = "The quick brown fox jumps over the lazy dog";

        await using var environment = await DaprTestEnvironment.CreateWithPooledNetworkAsync(cancellationToken: TestContext.Current.CancellationToken);
        await environment.StartAsync(TestContext.Current.CancellationToken);

        var harness = new DaprHarnessBuilder(componentsDir).BuildCryptography(containerKeyPath);
        await using var testApp = await DaprHarnessBuilder.ForHarness(harness)
            .ConfigureServices(builder =>
            {
                builder.Services.AddDaprEncryptionClient((sp, clientBuilder) =>
                {
                    var config = sp.GetRequiredService<IConfiguration>();
                    var grpcEndpoint = config["DAPR_GRPC_ENDPOINT"];
                    if (!string.IsNullOrEmpty(grpcEndpoint))
                        clientBuilder.UseGrpcEndpoint(grpcEndpoint);
                });
            })
            .BuildAndStartAsync();

        using var scope = testApp.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<DaprEncryptionClient>();

        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext).AsMemory();
        var encrypted = await client.EncryptAsync(ComponentName, plaintextBytes, kemKeyName,
            new EncryptionOptions(algorithm), TestContext.Current.CancellationToken);
        Assert.False(encrypted.IsEmpty);

        var decrypted = await client.DecryptAsync(ComponentName, encrypted, kemKeyName,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(plaintext, Encoding.UTF8.GetString(decrypted.Span));
    }

    [Fact]
    public async Task ShouldEncryptAndDecryptString()
    {
        var componentsDir = TestDirectoryManager.CreateTestDirectory("crypto-components");
        var containerKeyPath = PrepareKeys(componentsDir);
        const string plaintext = "The quick brown fox jumps over the lazy dog";

        await using var environment = await DaprTestEnvironment.CreateWithPooledNetworkAsync(cancellationToken: TestContext.Current.CancellationToken);
        await environment.StartAsync(TestContext.Current.CancellationToken);

        var harness = new DaprHarnessBuilder(componentsDir).BuildCryptography(containerKeyPath);
        await using var testApp = await DaprHarnessBuilder.ForHarness(harness)
            .ConfigureServices(builder =>
            {
                builder.Services.AddDaprEncryptionClient((sp, clientBuilder) =>
                {
                    var config = sp.GetRequiredService<IConfiguration>();
                    var grpcEndpoint = config["DAPR_GRPC_ENDPOINT"];
                    if (!string.IsNullOrEmpty(grpcEndpoint))
                        clientBuilder.UseGrpcEndpoint(grpcEndpoint);
                });
            })
            .BuildAndStartAsync();

        using var scope = testApp.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<DaprEncryptionClient>();

        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext).AsMemory();
        var encrypted = await client.EncryptAsync(ComponentName, plaintextBytes, KeyName,
            new EncryptionOptions(KeyWrapAlgorithm.Rsa), TestContext.Current.CancellationToken);
        Assert.False(encrypted.IsEmpty);

        var decrypted = await client.DecryptAsync(ComponentName, encrypted, KeyName,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(plaintext, Encoding.UTF8.GetString(decrypted.Span));
    }

    [Fact]
    public async Task ShouldEncryptAndDecryptSmallFile()
    {
        var componentsDir = TestDirectoryManager.CreateTestDirectory("crypto-components");
        var containerKeyPath = PrepareKeys(componentsDir);
        const string fileContent = "Hello from Dapr Cryptography integration tests!";

        await using var environment = await DaprTestEnvironment.CreateWithPooledNetworkAsync(cancellationToken: TestContext.Current.CancellationToken);
        await environment.StartAsync(TestContext.Current.CancellationToken);

        var harness = new DaprHarnessBuilder(componentsDir).BuildCryptography(containerKeyPath);
        await using var testApp = await DaprHarnessBuilder.ForHarness(harness)
            .ConfigureServices(builder =>
            {
                builder.Services.AddDaprEncryptionClient((sp, clientBuilder) =>
                {
                    var config = sp.GetRequiredService<IConfiguration>();
                    var grpcEndpoint = config["DAPR_GRPC_ENDPOINT"];
                    if (!string.IsNullOrEmpty(grpcEndpoint))
                        clientBuilder.UseGrpcEndpoint(grpcEndpoint);
                });
            })
            .BuildAndStartAsync();

        using var scope = testApp.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<DaprEncryptionClient>();

        // Encrypt the file content using the streaming overload, buffering all chunks in memory.
        using var inputStream = new MemoryStream(Encoding.UTF8.GetBytes(fileContent));
        var encryptedBuffer = new ArrayBufferWriter<byte>();
        await foreach (var chunk in client.EncryptAsync(ComponentName, inputStream, KeyName,
                           new EncryptionOptions(KeyWrapAlgorithm.Rsa), TestContext.Current.CancellationToken))
        {
            encryptedBuffer.Write(chunk.Span);
        }

        Assert.True(encryptedBuffer.WrittenCount > 0);

        // Decrypt using the streaming overload, collecting all chunks back into a buffer.
        using var encryptedStream = new MemoryStream(encryptedBuffer.WrittenMemory.ToArray());
        var decryptedBuffer = new ArrayBufferWriter<byte>();
        await foreach (var chunk in client.DecryptAsync(ComponentName, encryptedStream, KeyName,
                           cancellationToken: TestContext.Current.CancellationToken))
        {
            decryptedBuffer.Write(chunk.Span);
        }

        Assert.Equal(fileContent, Encoding.UTF8.GetString(decryptedBuffer.WrittenSpan));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldHandleConcurrentMultiChunkOperations(bool streaming)
    {
        await RunWithClientAsync(async (client, cancellationToken) =>
        {
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var plaintexts = Enumerable.Range(0, 4).Select(operation =>
            {
                var plaintext = new byte[1024 * 1024 + operation * 137];
                for (var index = 0; index < plaintext.Length; index++)
                    plaintext[index] = (byte)((index * 31 + operation * 67) % 256);

                return plaintext;
            }).ToArray();

            if (!streaming)
            {
                var bufferedEncryptions = plaintexts.Select(async plaintext =>
                {
                    await start.Task.WaitAsync(cancellationToken);

                    var encrypted = await client.EncryptAsync(ComponentName, plaintext.AsMemory(), KeyName,
                        new EncryptionOptions(KeyWrapAlgorithm.Rsa), cancellationToken);
                    Assert.False(encrypted.IsEmpty);
                    return encrypted;
                }).ToArray();

                start.SetResult(true);
                var bufferedPayloads = await Task.WhenAll(bufferedEncryptions);

                // Dapr 1.17.14 can reuse its pooled header buffer before concurrent decryptions
                // finish signature verification. Keep decryption sequential in this stress test.
                for (var index = 0; index < bufferedPayloads.Length; index++)
                {
                    var decrypted = await client.DecryptAsync(ComponentName, bufferedPayloads[index], KeyName,
                        cancellationToken: cancellationToken);
                    Assert.Equal(plaintexts[index], decrypted.ToArray());
                }

                return;
            }

            const int streamingBlockSizeInBytes = 64 * 1024;
            var encryptions = plaintexts.Select(async plaintext =>
            {
                await start.Task.WaitAsync(cancellationToken);

                using var inputStream = new MemoryStream(plaintext);
                var encryptedBuffer = new ArrayBufferWriter<byte>();
                await foreach (var chunk in client.EncryptAsync(ComponentName, inputStream, KeyName,
                                   new EncryptionOptions(KeyWrapAlgorithm.Rsa)
                                   {
                                       StreamingBlockSizeInBytes = streamingBlockSizeInBytes
                                   }, cancellationToken))
                {
                    encryptedBuffer.Write(chunk.Span);
                }

                Assert.True(encryptedBuffer.WrittenCount > 0);
                return encryptedBuffer.WrittenMemory.ToArray();
            }).ToArray();

            start.SetResult(true);
            var encryptedPayloads = await Task.WhenAll(encryptions);

            // Dapr 1.17.14 can reuse its pooled header buffer before concurrent decryptions
            // finish signature verification. Keep decryption sequential in this stress test.
            for (var index = 0; index < encryptedPayloads.Length; index++)
            {
                using var encryptedStream = new MemoryStream(encryptedPayloads[index]);
                var decryptedBuffer = new ArrayBufferWriter<byte>();
                await foreach (var chunk in client.DecryptAsync(ComponentName, encryptedStream, KeyName,
                                   new DecryptionOptions
                                   {
                                       StreamingBlockSizeInBytes = streamingBlockSizeInBytes
                                   }, cancellationToken))
                {
                    decryptedBuffer.Write(chunk.Span);
                }

                Assert.Equal(plaintexts[index], decryptedBuffer.WrittenMemory.ToArray());
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldSurfaceRpcExceptionForInvalidEncryptionKey(bool streaming)
    {
        await RunWithClientAsync(async (client, cancellationToken) =>
        {
            var plaintext = new byte[1024 * 1024];
            await Assert.ThrowsAsync<RpcException>(async () =>
            {
                if (!streaming)
                {
                    await client.EncryptAsync(ComponentName, plaintext.AsMemory(), "missing-key.pem",
                        new EncryptionOptions(KeyWrapAlgorithm.Rsa), cancellationToken);
                    return;
                }

                using var inputStream = new MemoryStream(plaintext);
                await foreach (var chunk in client.EncryptAsync(ComponentName, inputStream, "missing-key.pem",
                                   new EncryptionOptions(KeyWrapAlgorithm.Rsa), cancellationToken))
                {
                    _ = chunk.Length;
                }
            });
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldSurfaceRpcExceptionForInvalidCiphertext(bool streaming)
    {
        await RunWithClientAsync(async (client, cancellationToken) =>
        {
            var invalidCiphertext = Encoding.UTF8.GetBytes("This is not a Dapr encrypted message.");
            await Assert.ThrowsAsync<RpcException>(async () =>
            {
                if (!streaming)
                {
                    await client.DecryptAsync(ComponentName, invalidCiphertext.AsMemory(), KeyName,
                        cancellationToken: cancellationToken);
                    return;
                }

                using var inputStream = new MemoryStream(invalidCiphertext);
                await foreach (var chunk in client.DecryptAsync(ComponentName, inputStream, KeyName,
                                   cancellationToken: cancellationToken))
                {
                    _ = chunk.Length;
                }
            });
        });
    }

    private static async Task RunWithClientAsync(Func<DaprEncryptionClient, CancellationToken, Task> test)
    {
        var componentsDir = TestDirectoryManager.CreateTestDirectory("crypto-components");
        var containerKeyPath = PrepareKeys(componentsDir);

        await using var environment = await DaprTestEnvironment.CreateWithPooledNetworkAsync(cancellationToken: TestContext.Current.CancellationToken);
        await environment.StartAsync(TestContext.Current.CancellationToken);

        var harness = new DaprHarnessBuilder(componentsDir).BuildCryptography(containerKeyPath);
        await using var testApp = await DaprHarnessBuilder.ForHarness(harness)
            .ConfigureServices(builder =>
            {
                builder.Services.AddDaprEncryptionClient((sp, clientBuilder) =>
                {
                    var config = sp.GetRequiredService<IConfiguration>();
                    var grpcEndpoint = config["DAPR_GRPC_ENDPOINT"];
                    if (!string.IsNullOrEmpty(grpcEndpoint))
                        clientBuilder.UseGrpcEndpoint(grpcEndpoint);
                });
            })
            .BuildAndStartAsync();

        using var scope = testApp.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<DaprEncryptionClient>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await test(client, timeout.Token).WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task ShouldEncryptAndDecryptLargeTempFile()
    {
        var componentsDir = TestDirectoryManager.CreateTestDirectory("crypto-components");
        var containerKeyPath = PrepareKeys(componentsDir);

        var sourceTempFile = Path.GetTempFileName();
        var encryptedTempFile = Path.GetTempFileName();
        var decryptedTempFile = Path.GetTempFileName();

        try
        {
            // Create a 5 MB temp file filled with random bytes and record its MD5.
            const int fileSize = 5 * 1024 * 1024;
            var randomBytes = new byte[fileSize];
            Random.Shared.NextBytes(randomBytes);
            await File.WriteAllBytesAsync(sourceTempFile, randomBytes, TestContext.Current.CancellationToken);
            var sourceHash = MD5.HashData(randomBytes);

            await using var environment = await DaprTestEnvironment.CreateWithPooledNetworkAsync(cancellationToken: TestContext.Current.CancellationToken);
            await environment.StartAsync(TestContext.Current.CancellationToken);

            var harness = new DaprHarnessBuilder(componentsDir).BuildCryptography(containerKeyPath);
            await using var testApp = await DaprHarnessBuilder.ForHarness(harness)
                .ConfigureServices(builder =>
                {
                    builder.Services.AddDaprEncryptionClient((sp, clientBuilder) =>
                    {
                        var config = sp.GetRequiredService<IConfiguration>();
                        var grpcEndpoint = config["DAPR_GRPC_ENDPOINT"];
                        if (!string.IsNullOrEmpty(grpcEndpoint))
                            clientBuilder.UseGrpcEndpoint(grpcEndpoint);
                    });
                })
                .BuildAndStartAsync();

            using var scope = testApp.CreateScope();
            var client = scope.ServiceProvider.GetRequiredService<DaprEncryptionClient>();

            // Stream-encrypt the source file to a second temp file.
            {
                await using var sourceStream = new FileStream(sourceTempFile, FileMode.Open, FileAccess.Read);
                await using var encStream = new FileStream(encryptedTempFile, FileMode.Create, FileAccess.Write);
                await foreach (var chunk in client.EncryptAsync(ComponentName, sourceStream, KeyName,
                                   new EncryptionOptions(KeyWrapAlgorithm.Rsa), TestContext.Current.CancellationToken))
                {
                    await encStream.WriteAsync(chunk, TestContext.Current.CancellationToken);
                }
            }

            Assert.True(new FileInfo(encryptedTempFile).Length > 0);

            // Stream-decrypt the encrypted file to a third temp file.
            {
                await using var encStream = new FileStream(encryptedTempFile, FileMode.Open, FileAccess.Read);
                await using var decStream = new FileStream(decryptedTempFile, FileMode.Create, FileAccess.Write);
                await foreach (var chunk in client.DecryptAsync(ComponentName, encStream, KeyName,
                                   cancellationToken: TestContext.Current.CancellationToken))
                {
                    await decStream.WriteAsync(chunk, TestContext.Current.CancellationToken);
                }
            }

            // Verify round-trip integrity via MD5.
            var decryptedBytes = await File.ReadAllBytesAsync(decryptedTempFile, TestContext.Current.CancellationToken);
            Assert.Equal(sourceHash, MD5.HashData(decryptedBytes));
        }
        finally
        {
            File.Delete(sourceTempFile);
            File.Delete(encryptedTempFile);
            File.Delete(decryptedTempFile);
        }
    }
}

#pragma warning restore DAPR_CRYPTOGRAPHY
