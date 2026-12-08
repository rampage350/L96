L96 (L96_AWP) SPT 4.1 server + bundle mod, source project.

Build:   dotnet build -c Release     (needs the .NET 10 SDK; WTT-ServerCommonLib.dll is already in this folder)
Install: copy everything inside bin\Release\net10.0\ into  SPT\user\mods\L96_AWP\
         (it must contain L96_AWP.dll, config.json, bundles.json, db\ and bundles\). WTT-ServerCommonLib must be installed as a mod.

Bundles (built in Unity with Tools > Build AssetBundles):
   bundles\weapons\l96.bundle
   bundles\mags\mag_l96_standard.bundle, mag_l96_large_mag.bundle
   bundles\mods\l96_front_sight.bundle, l96_bipod_mount.bundle     <- NEW, must exist before the server starts

Slots (config.json "attachments"): mod_sight_front = L96 front sight only, mod_mount_001 = L96 bipod mount (takes all bipods),
mod_mount_002 = Magpul M-LOK 4.1" rail (hand grips only), mod_mount_003 / mod_mount_004 = laser rails 2"-3".
The server log lists every item it matched by name ("[L96 attach]" lines).
