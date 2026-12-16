Place the upstream REDELBE LR 2026-12-13 `REDELBE_LR_Sync.exe` here as `REDELBE_LR_Sync_Base.exe`
(expected SHA256: `E27E09161A038B750960C26FEC678121446D2EC2E1A752866974C09B427AC239`) before
running `dotnet publish` so it is embedded into the single-file `REDELBE_LR_Sync.exe`.

`*.exe` files are ignored by `.gitignore`; if `REDELBE_LR_Sync_Base.exe` is absent here at
build time, the project still compiles and resolves `REDELBE_LR_Sync_Base.exe` externally at
runtime from the executable directory or game folder.
