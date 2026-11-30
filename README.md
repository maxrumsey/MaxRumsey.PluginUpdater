# MaxRumsey.PluginUpdater

In-place updater for [vatSys](https://vatsys.sawbe.com/) plugins. It checks for a new release, downloads it, verifies its signature, and hot-swaps the running plugin without restarting vatSys. If a live swap isn't possible, it installs the update for the next restart instead.

| Project | Target | Purpose |
|---|---|---|
| `MaxRumsey.PluginUpdater` | net481 | The library. Ship it alongside your plugin DLL. |
| `MaxRumsey.PluginUpdater.OpenTelemetry` | net481 | Optional OTLP logs/traces add-on. |
| `MaxRumsey.PluginUpdater.Tool` | net8.0 | `plugin-sign`: offline key generation and manifest signing. |

## Building

The build needs vatSys installed (default `C:\Program Files (x86)\vatSys`), or you can override the path:

```sh
dotnet build MaxRumsey.PluginUpdater.slnx -c Release -p:VatSysDir="C:\path\to\vatSys"
dotnet test  MaxRumsey.PluginUpdater.slnx -c Release -p:VatSysDir="C:\path\to\vatSys"
```

## Key assumptions

Breaking one of these usually gives `RestartRequired` or `Refused`, not a broken install.

- **vatSys internals:** hot-swap reflects into vatSys's plugin host. If a vatSys update changes it, hot-swap turns off, but `InstallForRestartAsync` still works.
- **UI thread:** call `Initialise` from the plugin constructor, which runs on the UI thread. The swap runs on that thread.
- **Once per session:** each plugin can be hot-swapped once per vatSys session, and only one swap runs at a time across all plugins. Old assemblies stay in memory until restart.
- **`IDisposable`:** your plugin implements it, and `Dispose` stops all threads, timers and event subscriptions.
- **`AssemblyVersion`:** every changed DLL needs a new one. When any DLL changes, the plugin's own assembly needs one too. Changed native DLLs that are already loaded need a restart.
- **Plugin location:** use `Updater.GetInstalledLocation`, not `Assembly.Location`, to find files next to the plugin.
- **Plugin directory:** it must be writable (e.g. not under Program Files without elevation). If it isn't, `CheckForUpdateAsync` returns false and logs `check.not_writable`, and nothing is downloaded. Only files listed in a manifest are changed or removed.
- **HTTPS only:** both the version endpoint and the download URL must use HTTPS. The zip holds the release at its root, and every file in it must be in the manifest.
- **New build's version:** after updating, the plugin must report at least the version the endpoint advertised. Otherwise the updater treats it as an update loop and marks that version failed.
- **Failed versions:** a version that fails to install is never retried. Each plugin gets 2 attempts per session.
- **Signing key:** keep the private key offline. To rotate it, ship the new public key in a release signed with the old key.
- **State:** state lives in `%LOCALAPPDATA%\MaxRumsey.PluginUpdater`, which must never be inside a vatSys Plugins directory. Replaced files become `*.<timestamp>.old` and are deleted on the next start.

## Production use

### 1. Create a signing key (once)

```sh
plugin-sign keygen --out ./keys        # keys/private.pem stays offline; keys/public.txt goes in the plugin
```

### 2. Sign each release

```sh
plugin-sign sign ./release --name MyPlugin --version 42 --key ./keys/private.pem
plugin-sign verify ./release --name MyPlugin --pub <public key>   # optional sanity check
# Zip the *contents* of ./release and host the zip over HTTPS.
```

`--version` is a monotonically increasing integer. The updater refuses to install a manifest older than the newest one it has already seen.

### 3. Host a version endpoint

The endpoint is an HTTPS URL that returns `VERSION` or `VERSION#DOWNLOAD_URL`, e.g.:

```
1.4.0#https://example.com/releases/MyPlugin-1.4.0.zip
```

### 4. Wire it into the plugin

```csharp
using MaxRumsey.PluginUpdater;

public sealed class MyPlugin : IPlugin, IDisposable
{
    private const string PublicKey = "<contents of keys/public.txt>";
    private readonly Updater _updater;

    public MyPlugin()
    {
        _updater = Updater.Initialise(new UpdaterOptions
        {
            Plugin = this,
            Name = "MyPlugin",
            PluginDllPath = Updater.GetInstalledLocation(typeof(MyPlugin).Assembly),
        });

        if (!_updater.IsRecursiveUpdate)
            _ = UpdateAsync();
    }

    private async Task UpdateAsync()
    {
        try
        {
            var current = typeof(MyPlugin).Assembly.GetName().Version;
            if (!await _updater.CheckForUpdateAsync("https://example.com/MyPlugin/version.txt", current))
                return;

            await _updater.DownloadAndExtractAsync();
            await _updater.VerifyIntegrityAsync(PublicKey);   // throws IntegrityException on failure

            var result = await _updater.TryHotswapAsync();
            if (result.Status == HotswapStatus.RestartRequired && !result.InstalledForRestart)
                result = await _updater.InstallForRestartAsync();

            // result.Status: Success, RestartRequired, Refused, Busy, RolledBack, Failed
        }
        catch (Exception ex)
        {
            _updater.DiscardStaged();
            // log ex
        }
    }

    public void Dispose() { /* stop timers, threads, unsubscribe events */ }
}
```

## Development use

You can hot-swap a local build output without signing or hosting anything. Don't ship this path.

```csharp
#if DEBUG
_updater.RegisterFolder(@"C:\dev\MyPlugin\bin\Debug\net481");   // must not overlap the installed plugin dir
var result = await _updater.TryHotswapAsync(allowUnverified: true);
Debug.WriteLine(result);   // e.g. "Success: ..."
#endif
```

## Telemetry (optional)

Reference `MaxRumsey.PluginUpdater.OpenTelemetry` and enable it once per process. If no endpoint is set, it reads `OTEL_EXPORTER_OTLP_ENDPOINT` and falls back to `http://localhost:4318`.

```csharp
using MaxRumsey.PluginUpdater.OpenTelemetry;

var status = UpdaterTelemetry.Enable(new UpdaterTelemetryOptions
{
    Endpoint = new Uri("http://localhost:4318"),
    ServiceVersion = "1.4.0",
});
```

## Versioning note

The `AssemblyVersion` of both libraries is fixed at `1.0.0.0` permanently, and their public API is additive-only, because every plugin ships its own copy and they must all bind to one loaded instance. Release versions go in `FileVersion` / `InformationalVersion`.
