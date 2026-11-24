using Integration.DevKit.CredentialMgmt.Implementations;
using Integration.DevKit.ThreadLocks;
using Integration.DevKit.ThreadLocks.Settings;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace Integration.DevKit.CredentialMgmt.Tests;

public class FileSecretStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IDataProtectionProvider _provider;
    private readonly ThreadLockManager _threadLockManager = new ThreadLockManager();

    public FileSecretStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "devkit-credmgmt-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(_tempDir);

        // Key ring rooted at a temp folder (via the same AddDataProtection/PersistKeysToFileSystem
        // wiring Service_CredentialMgmt's "File" provider uses) — no real Windows user-profile dependency.
        var services = new ServiceCollection();
        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(_tempDir, "keys")));
        _provider = services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private FileSecretStore CreateStore(string appName = "TestApp") =>
        new(_provider, appName, Path.Combine(_tempDir, "secrets"), _threadLockManager);

    [Fact]
    public void SetKey_ThenGetKey_RoundTrips()
    {
        var store = CreateStore();

        var set = store.SetKey("container", "username", "alice");
        Assert.True(set.MethodSuccess);

        var get = store.GetKey("container", "username");
        Assert.True(get.MethodSuccess);
        Assert.Equal("alice", get.Result);
    }

    [Fact]
    public void GetKey_MissingKey_FailsWithKeyNotFoundException()
    {
        var store = CreateStore();
        store.SetKey("container", "username", "alice");

        var get = store.GetKey("container", "password");

        Assert.False(get.MethodSuccess);
        Assert.IsType<KeyNotFoundException>(get.Exception);
    }

    [Fact]
    public void GetKey_MissingContainer_FailsWithKeyNotFoundException()
    {
        var store = CreateStore();

        var get = store.GetKey("never-created", "username");

        Assert.False(get.MethodSuccess);
        Assert.IsType<KeyNotFoundException>(get.Exception);
    }

    [Fact]
    public void SetKey_MultipleKeysInSameContainer_AllPersist()
    {
        var store = CreateStore();

        store.SetKey("container", "username", "alice");
        store.SetKey("container", "password", "hunter2");

        Assert.Equal("alice", store.GetKey("container", "username").Result);
        Assert.Equal("hunter2", store.GetKey("container", "password").Result);
    }

    [Fact]
    public void SetKey_OverwritesExistingValue()
    {
        var store = CreateStore();
        store.SetKey("container", "username", "alice");

        store.SetKey("container", "username", "bob");

        Assert.Equal("bob", store.GetKey("container", "username").Result);
    }

    [Fact]
    public void DeleteKey_RemovesOnlyThatKey()
    {
        var store = CreateStore();
        store.SetKey("container", "username", "alice");
        store.SetKey("container", "password", "hunter2");

        var delete = store.DeleteKey("container", "username");

        Assert.True(delete.MethodSuccess);
        Assert.False(store.GetKey("container", "username").MethodSuccess);
        Assert.Equal("hunter2", store.GetKey("container", "password").Result);
    }

    [Fact]
    public void DeleteKey_MissingContainer_IsIdempotentSuccess()
    {
        var store = CreateStore();

        var delete = store.DeleteKey("never-created", "username");

        Assert.True(delete.MethodSuccess);
    }

    [Fact]
    public void DeleteKey_MissingKeyInExistingContainer_IsIdempotentSuccess()
    {
        var store = CreateStore();
        store.SetKey("container", "username", "alice");

        var delete = store.DeleteKey("container", "password");

        Assert.True(delete.MethodSuccess);
    }

    [Fact]
    public void DeleteSecret_RemovesEntireContainer()
    {
        var store = CreateStore();
        store.SetKey("container", "username", "alice");
        store.SetKey("container", "password", "hunter2");

        var delete = store.DeleteSecret("container");

        Assert.True(delete.MethodSuccess);
        Assert.False(store.GetKey("container", "username").MethodSuccess);
    }

    [Fact]
    public void DeleteSecret_MissingContainer_IsIdempotentSuccess()
    {
        var store = CreateStore();

        var delete = store.DeleteSecret("never-created");

        Assert.True(delete.MethodSuccess);
    }

    [Fact]
    public void SecretsAreStoredEncryptedOnDisk()
    {
        var store = CreateStore();
        store.SetKey("container", "username", "super-secret-plaintext-marker");

        var files = Directory.GetFiles(Path.Combine(_tempDir, "secrets"), "*.secret");
        Assert.Single(files);

        var rawContent = File.ReadAllText(files[0]);
        Assert.DoesNotContain("super-secret-plaintext-marker", rawContent);
    }

    [Fact]
    public void DifferentApplicationNames_AreIsolatedFromEachOther()
    {
        var storeA = CreateStore("AppA");
        var storeB = CreateStore("AppB");

        storeA.SetKey("container", "username", "alice");

        var getFromB = storeB.GetKey("container", "username");
        Assert.False(getFromB.MethodSuccess);
    }

    [Fact]
    public void Constructor_NullThreadLockManager_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new FileSecretStore(_provider, "TestApp", Path.Combine(_tempDir, "secrets"), null!));
    }

    [Fact]
    public async Task SetKey_ConcurrentCallsOnSameContainer_NoLostUpdates()
    {
        var store = CreateStore();
        const int concurrentWrites = 20;

        var tasks = Enumerable.Range(0, concurrentWrites)
            .Select(i => Task.Run(() => store.SetKey("container", $"key{i}", $"value{i}")))
            .ToArray();

        await Task.WhenAll(tasks);

        for (int i = 0; i < concurrentWrites; i++)
        {
            var get = store.GetKey("container", $"key{i}");
            Assert.True(get.MethodSuccess, $"key{i} was lost to a concurrent-write race.");
            Assert.Equal($"value{i}", get.Result);
        }
    }

    [Fact]
    public async Task SetKey_ConcurrentCallsOnDifferentContainers_AllPersistCorrectly()
    {
        var store = CreateStore();
        const int concurrentContainers = 10;

        var tasks = Enumerable.Range(0, concurrentContainers)
            .Select(i => Task.Run(() => store.SetKey($"container{i}", "value", $"v{i}")))
            .ToArray();

        await Task.WhenAll(tasks);

        for (int i = 0; i < concurrentContainers; i++)
        {
            var get = store.GetKey($"container{i}", "value");
            Assert.True(get.MethodSuccess);
            Assert.Equal($"v{i}", get.Result);
        }
    }

    [Fact]
    public void FileCopiedOverAnotherContainer_FailsToDecrypt()
    {
        // Every container used one protector, so container A's file copied over B's decrypted fine and B returned A's secrets
        var store = CreateStore();
        Assert.True(store.SetKey("ContainerA", "ConnectionString", "dummy-A").MethodSuccess);
        Assert.True(store.SetKey("ContainerB", "ConnectionString", "dummy-B").MethodSuccess);

        string secretsDir = Path.Combine(_tempDir, "secrets");
        File.Copy(Path.Combine(secretsDir, "TestApp_ContainerA.secret"), Path.Combine(secretsDir, "TestApp_ContainerB.secret"), overwrite: true);

        var get = store.GetKey("ContainerB", "ConnectionString");

        Assert.False(get.MethodSuccess);
        Assert.IsAssignableFrom<System.Security.Cryptography.CryptographicException>(get.Exception);
        Assert.Equal("dummy-A", store.GetKey("ContainerA", "ConnectionString").Result);
    }

    private string WriteLegacyFormatFile(string containerName, string json)
    {
        // The old format: the store-wide protector with no container binding and no "v2:" prefix
        string secretsDir = Path.Combine(_tempDir, "secrets");
        Directory.CreateDirectory(secretsDir);
        string path = Path.Combine(secretsDir, $"TestApp_{containerName}.secret");
        File.WriteAllText(path, _provider.CreateProtector("FileSecretStore").Protect(json));

        return path;
    }

    [Fact]
    public void LegacyFormatFile_IsRejectedByTheRegularMethods_AndLeftUntouched()
    {
        string path = WriteLegacyFormatFile("old", "{\"username\":\"alice\"}");
        string before = File.ReadAllText(path);
        var store = CreateStore();

        var get = store.GetKey("old", "username");
        var set = store.SetKey("old", "password", "x");

        Assert.False(get.MethodSuccess);
        Assert.IsAssignableFrom<System.Security.Cryptography.CryptographicException>(get.Exception);
        Assert.False(set.MethodSuccess); // must not replace the old secrets with a container holding only the new key
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void ConvertLegacyFiles_ConvertsOldFiles_AndSkipsOnesAlreadyConverted()
    {
        string oldPath = WriteLegacyFormatFile("old", "{\"username\":\"alice\"}");
        var store = CreateStore();
        Assert.True(store.SetKey("new", "username", "bob").MethodSuccess);

        var first = store.ConvertLegacyFiles();
        var second = store.ConvertLegacyFiles();

        Assert.True(first.MethodSuccess, first.Exception?.ToString());
        Assert.Equal(1, first.Result);
        Assert.True(second.MethodSuccess);
        Assert.Equal(0, second.Result);
        Assert.StartsWith("v2:", File.ReadAllText(oldPath));
        Assert.Equal("alice", store.GetKey("old", "username").Result);
        Assert.Equal("bob", store.GetKey("new", "username").Result);
    }

    [Fact]
    public void ConvertLegacyFiles_OneUnreadableFile_StillConvertsTheRest()
    {
        WriteLegacyFormatFile("good", "{\"username\":\"alice\"}");
        string secretsDir = Path.Combine(_tempDir, "secrets");
        File.WriteAllText(Path.Combine(secretsDir, "TestApp_broken.secret"), "not-ciphertext");
        var store = CreateStore();

        var convert = store.ConvertLegacyFiles();

        Assert.False(convert.MethodSuccess);
        Assert.Single(Assert.IsType<AggregateException>(convert.Exception).InnerExceptions);
        Assert.Equal("alice", store.GetKey("good", "username").Result);
    }

    [Fact]
    public void ConvertLegacyFiles_NoSecretsFolderYet_ConvertsNothing()
    {
        var convert = CreateStore().ConvertLegacyFiles();

        Assert.True(convert.MethodSuccess);
        Assert.Equal(0, convert.Result);
    }

    [Fact]
    public async Task TwoStoresWithSeparateLockManagers_NoLostUpdates()
    {
        // Separate ThreadLockManagers behave like two processes: the in-process lock doesn't see the other one.
        // Before the lock file, each could load the same state and one save wiped the other's keys.
        string secretsDir = Path.Combine(_tempDir, "secrets");
        var storeA = new FileSecretStore(_provider, "TestApp", secretsDir, new ThreadLockManager());
        var storeB = new FileSecretStore(_provider, "TestApp", secretsDir, new ThreadLockManager());
        const int writesPerStore = 15;

        // The first write creates the key ring, which is slow enough to push queued writers past the lock wait
        Assert.True(storeA.SetKey("warm-up", "key", "value").MethodSuccess);

        List<Task> writes = new List<Task>();

        for (int i = 0; i < writesPerStore; i++)
        {
            int index = i;
            writes.Add(Task.Run(() => Assert.True(storeA.SetKey("shared", $"a{index}", "x").MethodSuccess)));
            writes.Add(Task.Run(() => Assert.True(storeB.SetKey("shared", $"b{index}", "x").MethodSuccess)));
        }

        await Task.WhenAll(writes);

        for (int i = 0; i < writesPerStore; i++)
        {
            Assert.True(storeA.GetKey("shared", $"a{i}").MethodSuccess, $"a{i} was lost");
            Assert.True(storeA.GetKey("shared", $"b{i}").MethodSuccess, $"b{i} was lost");
        }
    }

    [Fact]
    public void ContainerNamesThatShareAFile_ShareOneLock()
    {
        // "a/b" and "a_b" both save to TestApp_a_b.secret; with separate locks, parallel writes lost each other's keys
        var store = CreateStore();
        const int writes = 12;

        // The first write creates the key ring, which is slow enough to push queued writers past the 5-second lock wait
        Assert.True(store.SetKey("warm-up", "key", "value").MethodSuccess);

        Parallel.For(0, writes, i =>
        {
            // Half the writes use each spelling, so both names hit the same file at once
            string containerName = "a_b";

            if (i % 2 == 0)
            {
                containerName = "a/b";
            }

            var set = store.SetKey(containerName, $"key{i}", $"value{i}");
            Assert.True(set.MethodSuccess, set.Exception?.ToString());
        });

        for (int i = 0; i < writes; i++)
        {
            var get = store.GetKey("a_b", $"key{i}");
            Assert.True(get.MethodSuccess, $"key{i} was lost");
            Assert.Equal($"value{i}", get.Result);
        }
    }
}
