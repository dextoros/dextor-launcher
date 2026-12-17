using DexTor.Provisioner;

// The command lives in ProvisionerCommand so the portable launcher can run the same code
// in its own elevated process; this executable remains for the folder build.
// Elevated from here on: no library is looked for beside the executable.
DexTor.Contracts.ProcessHardening.RestrictLibrarySearchToSystem32();
return await ProvisionerCommand.RunAsync(args);
