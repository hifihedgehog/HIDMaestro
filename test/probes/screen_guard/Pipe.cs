// What the battery asks the guard, over a pipe both sessions reach: one line
// in, one line of JSON out. "state" reads, "take" also clears the list of
// changes, and "end" closes the guard.
using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

internal static class Pipe
{
    public static void Serve(string name, GuardWindow guard)
    {
        // The battery can run as another account than the signed-in user, so
        // the pipe opens to administrators and SYSTEM.
        var acl = new PipeSecurity();
        foreach (var sid in new IdentityReference[] { new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                                                      new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), WindowsIdentity.GetCurrent().User! })
            acl.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        while (true)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, acl);
                pipe.WaitForConnection();
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                string? ask = reader.ReadLine();
                writer.WriteLine(JsonSerializer.Serialize(guard.State(ask == "take")));
                pipe.WaitForPipeDrain();
                if (ask == "end") guard.End(0, "the battery closed it");
            }
            catch (IOException) { }
        }
    }
}
