// The deploy policy under the design note's decision (c): "the V2
// controllers take precedence over and supersede the V1".
//
// A create's deploy gate runs the policy when the driver store lacks a
// package of either INF or the newest package of either is older than this
// build's, and confirms the installed-payload record only when neither is.
// Over an older driver nothing holds, the policy deploys in full. Over an
// older driver, either INF, that running programs' controllers hold, it adds
// this build's packages beside the old ones and removes nothing: no device
// is updated and nothing is refused. A newer driver is kept.
//
// After the deploy step the create waits for the device to start. The wait
// also ends at once when the driver failed its add or start, by the
// devnode's problem or the driver's error word, and the create then throws
// HMDriverVersionException naming the value the driver could not read. A
// failed start the devnode shows while Windows has a device installation
// pending is held until the queue empties, and a wait that runs out takes
// any problem the devnode shows as the verdict. A device that started is
// checked for a driver whose range of protocols holds 4.
//
// On a machine whose Windows refuses HIDMaestro's driver package
// (DriverSigningPolicy), and whose store holds no HIDMaestro package, the
// UMDF2 InstallDriver and a create's gate throw HMDriverSigningException and
// run no deploy step. With a package in the store the deploy is tried as on
// any machine.
//
// The checks run the gate on machines of their own (DriverDeploy.Machine):
// a driver store, a census and a lock the check gives, the deploy steps
// recorded. Nothing touches the real store.
using System;
using System.Collections.Generic;
using System.Linq;
using HIDMaestro;
using HIDMaestro.Internal;

internal static class Deploy
{
    public static int Run()
    {
        var c = new Checks("deploy");
        Section(c, "the gate", Gate);
        Section(c, "the start", Start);
        Section(c, "a USB/IP device a driver package binds as a composite", CreateWaits.Composites);
        Section(c, "an install that restarts a HID collection", CreateWaits.Restarts);
        Section(c, "the deploy lock", LockHandle);
        Section(c, "what HMDriverVersionException says", Cases);
        Section(c, "a refused create", RefusedCreate);
        Section(c, "a Windows that refuses HIDMaestro's package", SigningRefused);
        // The deploy refuses no holder (decision (c)), so the list of holders
        // that refusal named went with it. Until this check DriverDeploy
        // still carried Describe, with no caller.
        c.Run("DriverDeploy carries no holder list for a refusal it no longer makes", () =>
        {
            var m = typeof(DriverDeploy).GetMethod("Describe", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            return (m == null, m == null ? "none" : m.ToString()!);
        });
        return c.Failures;
    }

    static void Section(Checks c, string name, Action<Checks> body)
    {
        try { body(c); }
        catch (Exception e) when (e is TypeLoadException or MissingMemberException)
        {
            c.Check($"{name}: the SDK has the members these checks call", false, $"{e.GetType().Name}: {e.Message}");
        }
    }

    static DriverDeploy.DriverStamp Stamp(int major, int minor, int patch, int build = 1) =>
        new(new DateTime(2026, 10, 1), new Version(major, minor, patch, build));

    /// <summary>x64 with code integrity on, as the two x64 test machines
    /// read on 2026-11-17.</summary>
    static readonly DriverSigningPolicy.Verdict Installs = DriverSigningPolicy.VerdictOf(
        new DriverSigningPolicy.Inputs(0x1, false, System.Runtime.InteropServices.Architecture.X64));

    /// <summary>Windows 11 on ARM64: the options the Surface read on
    /// 2026-11-17.</summary>
    static readonly DriverSigningPolicy.Verdict Refusing = DriverSigningPolicy.VerdictOf(
        new DriverSigningPolicy.Inputs(0xF405, true, System.Runtime.InteropServices.Architecture.Arm64));

    /// <summary>A machine: the two INFs' packages, this build's stamp, the
    /// census, and what the policy did.</summary>
    sealed class FakeMachine : DriverDeploy.DeployMachine
    {
        public readonly Dictionary<string, List<DriverDeploy.DriverStamp>> Store = new(StringComparer.OrdinalIgnoreCase)
        {
            ["hidmaestro.inf"] = new(), ["hidmaestro_xusb.inf"] = new(),
        };
        public DriverDeploy.DriverStamp Build = Stamp(2, 0, 0, 7);
        public OwnerCensus Census_ = new();
        public string? Manifest;
        public readonly List<string> Calls = new();
        const string Ours = "this-build";
        /// <summary>What this machine's Windows requires of a driver
        /// package. A machine that installs HIDMaestro's unless a check
        /// says otherwise, whatever the machine the check runs on.</summary>
        public DriverSigningPolicy.Verdict Signing_ = Installs;

        public FakeMachine Holding(params DriverDeploy.DriverStamp[] both)
        {
            foreach (var s in both) { Store["hidmaestro.inf"].Add(s); Store["hidmaestro_xusb.inf"].Add(s); }
            Manifest = "another-build";
            return this;
        }

        public FakeMachine HeldByV1()
        {
            Census_.Devices.Add(new OwnerCensus.DeviceGroup("HM_0000", 0,
                new List<string> { @"ROOT\HIDCLASS\HM_0000" }, OwnerCensus.Owner.LiveLegacy, null));
            return this;
        }

        internal override IDisposable Lock() => new Nothing();
        internal override List<DriverDeploy.DriverStamp> Stamps(string infName) => Store[infName];
        internal override DriverDeploy.DriverStamp Embedded(string infName) => Build;
        internal override OwnerCensus Census() { Calls.Add("census"); return Census_; }
        internal override bool FastPath() => Manifest == Ours && StoreHasBothPackages();
        internal override void MarkConfirmed() { }
        internal override string? ManifestHash() => Manifest;
        internal override bool StoreHasBothPackages() => Store.Values.All(v => v.Count > 0);
        internal override void Deploy()
        {
            Calls.Add("deploy");
            foreach (var v in Store.Values) { v.Clear(); v.Add(Build); }
            Manifest = Ours;
        }
        internal override void AddPackages(IReadOnlyCollection<string> infs)
        {
            foreach (var inf in infs) { Calls.Add("add " + inf); Store[inf].Add(Build); }
        }
        internal override void RecordPayload() => Manifest = Ours;
        internal override void PruneStaging() { }
        internal override DriverSigningPolicy.Verdict Signing() => Signing_;

        sealed class Nothing : IDisposable { public void Dispose() { } }
    }

    /// <summary>The gate on a machine, the real machine put back after.</summary>
    static T On<T>(FakeMachine m, Func<T> body)
    {
        var machine = DriverDeploy.Machine;
        DriverDeploy.Machine = m;
        DriverDeploy.ForgetConfirmed();
        try { return body(); }
        finally
        {
            DriverDeploy.Machine = machine;
            DriverDeploy.ForgetConfirmed();
        }
    }

    /// <summary>A create's deploy gate for <paramref name="token"/>, called
    /// by reflection so the check also runs against an SDK whose gate took
    /// a second argument, the removed coexistence setting's, given false
    /// there.</summary>
    static bool Gate(string token)
    {
        var f = typeof(DriverDeploy).GetMethod("EnsureForCreate", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            ?? throw new MissingMethodException("DriverDeploy", "EnsureForCreate");
        object[] args = f.GetParameters().Length == 1 ? new object[] { token } : new object[] { token, false };
        try { return (bool)f.Invoke(null, args)!; }
        catch (System.Reflection.TargetInvocationException x) when (x.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(x.InnerException).Throw();
            throw;
        }
    }

    static string Refusal(Func<bool> create)
    {
        try { return create() ? "deployed" : "passed"; }
        catch (HMDriverVersionException e)
        {
            return $"refused, {e.InstalledVersion} below {e.MinimumVersion}: {string.Join("; ", e.Blockers)}";
        }
    }

    static void SigningRefused(Checks c)
    {
        const string Token = "HM_0001";
        string Calls(FakeMachine m) => string.Join(", ", m.Calls);
        bool Stepped(FakeMachine m) => m.Calls.Any(x => x == "deploy" || x.StartsWith("add ", StringComparison.Ordinal));
        string Threw(Action act)
        {
            try { act(); return "returned"; }
            catch (HMDriverSigningException) { return "HMDriverSigningException"; }
        }

        c.Check("the two verdicts the checks use differ as named (positive control)",
                Installs.CanInstallDriver && !Refusing.CanInstallDriver && Refusing.Refuses,
                $"{Installs.Refuses} / {Refusing.Refuses}");
        c.Run("an empty store: InstallDriver throws HMDriverSigningException and runs no deploy step", () =>
        {
            var m = new FakeMachine { Signing_ = Refusing };
            string r = On(m, () => Threw(() => DriverDeploy.Run()));
            return (r == "HMDriverSigningException" && !Stepped(m), $"{r}, [{Calls(m)}]");
        });
        c.Run("an empty store: a create's gate throws the same and runs no deploy step", () =>
        {
            var m = new FakeMachine { Signing_ = Refusing };
            string r = On(m, () => Threw(() => Gate(Token)));
            return (r == "HMDriverSigningException" && !Stepped(m), $"{r}, [{Calls(m)}]");
        });
        c.Run("an empty store: the question the constructor's prewarm asks answers yes", () =>
        {
            var m = new FakeMachine { Signing_ = Refusing };
            bool stops = On(m, DriverDeploy.SigningStopsDeploy);
            return (stops, stops.ToString());
        });
        c.Run("the exception's message is the neutral one, naming the backend that runs the controller", () =>
        {
            var m = new FakeMachine { Signing_ = Refusing };
            string? message = On(m, () =>
            {
                try { DriverDeploy.Run(); return null; }
                catch (HMDriverSigningException e) { return e.Message; }
            });
            return (message == HMDriverSigningException.DefaultMessage, message ?? "no exception");
        });
        c.Run("a package in the store shows the machine took one: the deploy is tried", () =>
        {
            var m = new FakeMachine { Signing_ = Refusing }.Holding(Stamp(1, 12, 0));
            bool stops = false;
            string r = On(m, () =>
            {
                stops = DriverDeploy.SigningStopsDeploy();
                return Threw(() => DriverDeploy.Run());
            });
            return (r == "returned" && !stops && m.Calls.Contains("deploy"), $"{r}, stops {stops}, [{Calls(m)}]");
        });
        c.Run("one INF's package alone in the store counts as a package", () =>
        {
            var m = new FakeMachine { Signing_ = Refusing };
            m.Store["hidmaestro_xusb.inf"].Add(Stamp(1, 12, 0));
            bool stops = On(m, DriverDeploy.SigningStopsDeploy);
            return (!stops, stops.ToString());
        });
        c.Run("a machine that installs HIDMaestro's package deploys onto an empty store (control)", () =>
        {
            var m = new FakeMachine();
            bool stops = true;
            string r = On(m, () =>
            {
                stops = DriverDeploy.SigningStopsDeploy();
                return Threw(() => DriverDeploy.Run());
            });
            return (r == "returned" && !stops && m.Calls.Contains("deploy"), $"{r}, stops {stops}, [{Calls(m)}]");
        });
    }

    static void Gate(Checks c)
    {
        const string Token = "HM_0001";
        c.Check("the floor is 2.0.0", DriverDeploy.MinimumDriverVersion == new Version(2, 0, 0), DriverDeploy.MinimumDriverVersion.ToString());

        // Decision (c): a create installs its own driver over an older one,
        // whoever runs on it, by adding its packages beside the old ones,
        // with no device updated and no package removed. At 7f6bf5b3 each
        // held case below was refused with HMDriverVersionException or kept
        // the older driver.
        bool Has(FakeMachine m, string inf, DriverDeploy.DriverStamp s) => m.Store[inf].Any(x => x.CompareTo(s) == 0);
        bool Ours(FakeMachine m) => Has(m, "hidmaestro.inf", m.Build) && Has(m, "hidmaestro_xusb.inf", m.Build);
        string Calls(FakeMachine m) => string.Join(", ", m.Calls);
        foreach (var (name, stamp) in new[] { ("v1.12.0's", Stamp(1, 12, 0)), ("an older 2.0.0 build's", Stamp(2, 0, 0, 3)) })
            c.Run($"{name} two packages held by a running program: the create adds this build's beside them, deploys nothing and removes nothing", () =>
            {
                var m = new FakeMachine().Holding(stamp).HeldByV1();
                string r = On(m, () => Refusal(() => Gate(Token)));
                return (r == "deployed" && Ours(m) && Has(m, "hidmaestro.inf", stamp) && Has(m, "hidmaestro_xusb.inf", stamp)
                        && !m.Calls.Contains("deploy"), $"{r}, {Calls(m)}");
            });
        c.Run("after the add the gate confirms the record, and the next create takes the fast return", () =>
        {
            var m = new FakeMachine().Holding(Stamp(1, 12, 0)).HeldByV1();
            int before = 0;
            string r = On(m, () =>
            {
                Gate(Token);
                before = m.Calls.Count;
                return Refusal(() => Gate("HM_0002"));
            });
            return (r == "passed" && m.Calls.Count == before, $"{r}, {m.Calls.Count - before} more steps");
        });
        c.Run("InstallDriver over v1.12.0's held packages adds this build's and returns Upgraded", () =>
        {
            var m = new FakeMachine().Holding(Stamp(1, 12, 0)).HeldByV1();
            var outcome = On(m, () => DriverDeploy.Run());
            return (outcome == HMDriverInstallOutcome.Upgraded && Ours(m) && !m.Calls.Contains("deploy"), $"{outcome}, {Calls(m)}");
        });
        c.Run("v1.12.0's two packages with no holder: a full deploy", () =>
        {
            var m = new FakeMachine().Holding(Stamp(1, 12, 0));
            string r = On(m, () => Refusal(() => Gate(Token)));
            return (r == "deployed" && m.Calls.Contains("deploy"), $"{r}, {Calls(m)}");
        });
        // One INF behind the other.
        FakeMachine Split(DriverDeploy.DriverStamp main)
        {
            var m = new FakeMachine();
            m.Store["hidmaestro.inf"].Add(main);
            m.Store["hidmaestro_xusb.inf"].Add(Stamp(1, 12, 0));
            m.Manifest = "another-build";
            return m;
        }
        foreach (var (name, main) in new[] { ("an older 2.0.0 build's", Stamp(2, 0, 0, 3)), ("this build's", Stamp(2, 0, 0, 7)), ("a newer 2.0.1", Stamp(2, 0, 1, 1)) })
            c.Run($"{name} hidmaestro.inf beside a held 1.12.0 hidmaestro_xusb.inf: this build's XUSB package is added, nothing removed", () =>
            {
                var m = Split(main).HeldByV1();
                string r = On(m, () => Refusal(() => Gate(Token)));
                return (!r.StartsWith("refused", StringComparison.Ordinal) && Has(m, "hidmaestro_xusb.inf", m.Build)
                        && Has(m, "hidmaestro_xusb.inf", Stamp(1, 12, 0)) && Has(m, "hidmaestro.inf", main) && !m.Calls.Contains("deploy"),
                        $"{r}, {Calls(m)}");
            });
        FakeMachine LoneXusb()
        {
            var m = new FakeMachine();
            m.Store["hidmaestro_xusb.inf"].Add(Stamp(1, 12, 0));
            m.Manifest = "another-build";
            return m;
        }
        c.Run("a lone held 1.12.0 hidmaestro_xusb.inf: this build's two packages are added beside it", () =>
        {
            var m = LoneXusb().HeldByV1();
            string r = On(m, () => Refusal(() => Gate(Token)));
            return (r == "deployed" && Ours(m) && Has(m, "hidmaestro_xusb.inf", Stamp(1, 12, 0)) && !m.Calls.Contains("deploy"), $"{r}, {Calls(m)}");
        });
        c.Run("a lone 1.12.0 hidmaestro_xusb.inf, nothing held: a full deploy", () =>
        {
            var m = LoneXusb();
            string r = On(m, () => Refusal(() => Gate(Token)));
            return (r == "deployed" && m.Calls.Contains("deploy"), $"{r}, {Calls(m)}");
        });
        c.Run("a newer 2.0.1 driver, both INFs, held: kept, nothing added", () =>
        {
            var m = new FakeMachine().Holding(Stamp(2, 0, 1, 1)).HeldByV1();
            var outcome = On(m, () => DriverDeploy.Run());
            return (outcome == HMDriverInstallOutcome.KeptNewer && !m.Calls.Any(x => x.StartsWith("add", StringComparison.Ordinal)) && !m.Calls.Contains("deploy"),
                    $"{outcome}, {Calls(m)}");
        });
        c.Run("this build's hidmaestro.inf held, with no hidmaestro_xusb.inf package: this build's XUSB package is added", () =>
        {
            var m = new FakeMachine().HeldByV1();
            m.Store["hidmaestro.inf"].Add(m.Build);
            m.Manifest = "another-build";
            string r = On(m, () => Refusal(() => Gate(Token)));
            return (m.Calls.Contains("add hidmaestro_xusb.inf") && !m.Calls.Contains("deploy"), $"{r}, {Calls(m)}");
        });
    }

    // ── The start ────────────────────────────────────────────────────────

    /// <summary>The waits and the post-start check on a devnode the check
    /// gives (DeviceOrchestrator's DevnodeStatus, HidChildOf and
    /// DriverHalf), the real ones put back after.</summary>
    /// <summary>Runs <paramref name="body"/> on a machine given by the
    /// functions: a devnode's status, its HID child, the driver's half of
    /// the version section, and Windows' installation queue, which answers
    /// CMP_WaitNoPendingInstallEvents (none pending unless
    /// <paramref name="installs"/> says otherwise).</summary>
    static T With<T>(Func<string, (bool, uint, uint)> status, Func<string, string?> child,
                     Func<int, (int, int, Version?, int)> half, Func<T> body, Func<uint, uint>? installs = null)
    {
        var (s0, c0, h0) = (DeviceOrchestrator.DevnodeStatus, DeviceOrchestrator.HidChildOf, DeviceOrchestrator.DriverHalf);
        var q0 = DeviceManager.InstallQueueHook;
        // The removal test locates the real devnode, and a real controller
        // another program holds can have Node's id. The check's machine has
        // no devnode pending removal. By reflection, for an SDK without it.
        var removal = typeof(DeviceOrchestrator).GetField("RemovalPending", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        object? r0 = removal?.GetValue(null);
        DeviceOrchestrator.DevnodeStatus = id => status(id);
        DeviceOrchestrator.HidChildOf = child;
        DeviceOrchestrator.DriverHalf = i => half(i);
        DeviceManager.InstallQueueHook = installs ?? (_ => NonePending);
        removal?.SetValue(null, (Func<string, bool>)(_ => false));
        try { return body(); }
        finally
        {
            (DeviceOrchestrator.DevnodeStatus, DeviceOrchestrator.HidChildOf, DeviceOrchestrator.DriverHalf) = (s0, c0, h0);
            DeviceManager.InstallQueueHook = q0;
            removal?.SetValue(null, r0);
        }
    }

    // CMP_WaitNoPendingInstallEvents' answers: WAIT_OBJECT_0 and WAIT_TIMEOUT.
    const uint NonePending = 0x0, Pending = 0x102;

    const uint HasProblem = 0x400, Started = 0x8;
    const string Node = @"ROOT\HIDCLASS\HM_0003";

    /// <summary>Runs DeviceOrchestrator.AwaitCompanionInterface on a
    /// companion the check gives: whether the interface is there at each
    /// wait, the devnode's status and Windows' installation queue as the
    /// waits go by. Returns the waits, the restarts between them and what
    /// the call threw. By reflection, so the probe builds against an SDK
    /// that lacks the members.</summary>
    static (int Waits, int Restarts, Exception? Error) Companion(Func<int, bool> arrives, Func<int, (bool, uint, uint)> status, Func<int, uint> installs)
    {
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var t = typeof(DeviceOrchestrator);
        var waitField = t.GetField("CompanionInterfaceWait", F) ?? throw new MissingMemberException("DeviceOrchestrator", "CompanionInterfaceWait");
        var restartField = t.GetField("CompanionRestart", F) ?? throw new MissingMemberException("DeviceOrchestrator", "CompanionRestart");
        var awaitInterface = t.GetMethod("AwaitCompanionInterface", F) ?? throw new MissingMethodException("DeviceOrchestrator", "AwaitCompanionInterface");
        object? w0 = waitField.GetValue(null), r0 = restartField.GetValue(null);
        int waits = 0, restarts = 0;
        waitField.SetValue(null, (Func<string, int, bool>)((_, _) => arrives(++waits)));
        restartField.SetValue(null, (Func<string, bool>)(_ => { restarts++; return true; }));
        try
        {
            Exception? error = null;
            With(_ => status(waits), _ => null, _ => (0, 0, null, 0), () =>
            {
                try { awaitInterface.Invoke(null, new object[] { @"SWD\HIDMAESTRO\HM_XUSB_7777", 3 }); }
                catch (System.Reflection.TargetInvocationException x) { error = x.InnerException; }
                return 0;
            }, _ => installs(waits));
            return (waits, restarts, error);
        }
        finally
        {
            waitField.SetValue(null, w0);
            restartField.SetValue(null, r0);
        }
    }

    static void Start(Checks c)
    {
        // "Within one poll" counts the polls, each one HID child lookup, so
        // a slow machine cannot fail it: a wait that misses the failure
        // polls until its budget runs out. The time is information.
        c.Run("a devnode whose driver failed its start and set its error word: the wait ends within one 25 ms poll and the create throws HMDriverVersionException naming FeatureAnswers", () =>
        {
            int polls = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (wait, error) = With(_ => (true, HasProblem, 10u), _ => { polls++; return null; }, _ => (4, 4, new Version(2, 0, 0), 1), () =>
                (DeviceOrchestrator.WaitForHidChild(Node, 3, 10_000), DeviceOrchestrator.StartError(Node, 3)));
            long ms = sw.ElapsedMilliseconds;
            return (wait == DeviceOrchestrator.StartWait.Failed && polls <= 1 && error is HMDriverVersionException v
                    && v.Message.Contains("FeatureAnswers", StringComparison.Ordinal) && v.Blockers.SequenceEqual(new[] { Node }),
                    $"{wait} after {polls} poll(s), {ms} ms: {error.GetType().Name}: {error.Message}");
        });
        c.Run("a failed add with no error word ends the wait as well, and names the problem", () =>
        {
            var (wait, error) = With(_ => (true, HasProblem, 31u), _ => null, _ => (0, 0, null, 0), () =>
                (DeviceOrchestrator.WaitForHidChild(Node, 3, 10_000), DeviceOrchestrator.StartError(Node, 3)));
            return (wait == DeviceOrchestrator.StartWait.Failed && error is not HMDriverVersionException
                    && error.Message.Contains("problem code 31", StringComparison.Ordinal), $"{wait}: {error.Message}");
        });
        // Every code a failed driver leaves ends the wait, and the error
        // names it: 10, 31 and 37 (cfg.h:77, 98, 104), 39 for a driver that
        // did not load (106), and 43 for a driver that failed after its
        // start, as a crashed UMDF host leaves it (110). At bde72499 39 and
        // 43 waited out the budget.
        foreach (uint code in new uint[] { 10, 31, 37, 39, 43 })
            c.Run($"problem {code} ends the wait within one poll, and the error names it", () =>
            {
                int polls = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var (wait, error) = With(_ => (true, HasProblem, code), _ => { polls++; return null; }, _ => (0, 0, null, 0), () =>
                    (DeviceOrchestrator.WaitForHidChild(Node, 3, 2_000), DeviceOrchestrator.StartError(Node, 3)));
                long ms = sw.ElapsedMilliseconds;
                return (wait == DeviceOrchestrator.StartWait.Failed && polls <= 1 && error.Message.Contains($"problem code {code}", StringComparison.Ordinal),
                        $"{wait} after {polls} poll(s), {ms} ms: {error.Message}");
            });
        // A record Windows flagged for reinstall comes back with
        // CM_PROB_REINSTALL, then a failed start, until the install it queues
        // restarts the device: S59 measured problem 10 for 100 ms on the
        // Series pad's record after its package came back. At ba94d207 the
        // first poll ended the create.
        c.Run("a failed start while Windows has an installation pending does not end the wait, and the child that then appears ends it", () =>
        {
            int polls = 0;
            var wait = With(_ => polls < 4 ? (true, HasProblem, 10u) : (true, Started, 0u),
                            _ => ++polls >= 5 ? @"HID\HM_0003\1" : null, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForHidChild(Node, 3, 10_000),
                            _ => polls < 4 ? Pending : NonePending);
            return (wait == DeviceOrchestrator.StartWait.Done && polls == 5, $"{wait} after {polls} polls");
        });
        c.Run("a parent that fails its start while an installation is pending does not end the child's start wait, and its start does", () =>
        {
            int polls = 0;
            const string Child = @"HID\HM_0003\1";
            var wait = With(id => id == Child ? (++polls >= 4 ? (true, Started, 0u) : (true, 0u, 0u)) : (polls < 3 ? (true, HasProblem, 10u) : (true, Started, 0u)),
                            _ => Child, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForDeviceStarted(Child, Node, 3, 10_000),
                            _ => polls < 3 ? Pending : NonePending);
            // polls counts the child's status reads, two a poll.
            return (wait == DeviceOrchestrator.StartWait.Done && polls >= 4, $"{wait} after {polls} status reads");
        });
        // A failure that lasts the whole wait stands, an installation pending
        // or not, so a device that never starts still fails the create.
        c.Run("a failed start that outlasts the wait is the verdict while an installation stays pending", () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (wait, started) = With(_ => (true, HasProblem, 10u), _ => null, _ => (0, 0, null, 0),
                () => (DeviceOrchestrator.WaitForHidChild(Node, 3, 300), DeviceOrchestrator.WaitForDeviceStarted(@"HID\HM_0003\1", Node, 3, 300)),
                _ => Pending);
            long ms = sw.ElapsedMilliseconds;
            return (wait == DeviceOrchestrator.StartWait.Failed && started == DeviceOrchestrator.StartWait.Failed, $"{wait} and {started} in {ms} ms");
        });
        c.Run("the error word ends the wait at once even while an installation is pending", () =>
        {
            int polls = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var wait = With(_ => (true, HasProblem, 10u), _ => { polls++; return null; }, _ => (4, 4, new Version(2, 0, 0), 1),
                () => DeviceOrchestrator.WaitForHidChild(Node, 3, 10_000), _ => Pending);
            long ms = sw.ElapsedMilliseconds;
            return (wait == DeviceOrchestrator.StartWait.Failed && polls <= 1, $"{wait} after {polls} poll(s), {ms} ms");
        });
        // A USB/IP device refuses the start of a record that holds another
        // profile's xinputhid values, is unplugged, and is plugged in again
        // with its own (UsbipEmulatedDevice.TransportReady). Until then its
        // failed start is no verdict. At f31d52a8 a plain profile's wait did
        // not ask, so a look between the refusal and the unplug failed the
        // create.
        const string Kid = @"HID\HM_0003\1";
        c.Run("a start the device refused itself does not end the wait while the device settles, and the child that then appears does", () =>
        {
            int polls = 0;
            var wait = With(_ => polls < 4 ? (true, HasProblem, 10u) : (true, Started, 0u),
                            _ => ++polls >= 5 ? Kid : null, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForHidChild(Node, 3, 10_000, () => polls < 4));
            return (wait == DeviceOrchestrator.StartWait.Done && polls == 5, $"{wait} after {polls} polls");
        });
        c.Run("nor does it end the wait for the child's start", () =>
        {
            int reads = 0;
            var wait = With(id => id == Kid ? (++reads >= 6 ? (true, Started, 0u) : (true, 0u, 0u)) : (reads < 5 ? (true, HasProblem, 10u) : (true, Started, 0u)),
                            _ => Kid, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForDeviceStarted(Kid, Node, 3, 10_000, () => reads < 5));
            return (wait == DeviceOrchestrator.StartWait.Done && reads >= 6, $"{wait} after {reads} reads of the child's status");
        });
        // The device settles before it refuses, so the answer read after the
        // failure is true. A thread held up between the two reads for the
        // whole re-plug reads false, and the second look finds the start.
        c.Run("a refusal whose re-plug ends between the read of the failure and the answer does not end the wait", () =>
        {
            int reads = 0, polls = 0;
            var wait = With(_ => ++reads == 1 ? (true, HasProblem, 10u) : (true, Started, 0u),
                            _ => ++polls >= 3 ? Kid : null, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForHidChild(Node, 3, 10_000, () => false));
            return (wait == DeviceOrchestrator.StartWait.Done && polls == 3, $"{wait} after {polls} polls, {reads} status reads");
        });
        c.Run("the same failure on a device that refuses no start ends the wait at the first look", () =>
        {
            int reads = 0, polls = 0;
            var wait = With(_ => ++reads == 1 ? (true, HasProblem, 10u) : (true, Started, 0u),
                            _ => ++polls >= 3 ? Kid : null, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForHidChild(Node, 3, 10_000));
            return (wait == DeviceOrchestrator.StartWait.Failed && reads == 1, $"{wait} after {reads} status read(s)");
        });
        c.Run("a failed start of a device that settles no longer ends the wait at the second look, and at once when the time runs out", () =>
        {
            int reads = 0;
            var wait = With(_ => { reads++; return (true, HasProblem, 10u); }, _ => null, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForHidChild(Node, 3, 10_000, () => false));
            int first = reads;
            var last = With(_ => (true, HasProblem, 28u), _ => null, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForHidChild(Node, 3, 300, () => false));
            return (wait == DeviceOrchestrator.StartWait.Failed && first == 2 && last == DeviceOrchestrator.StartWait.Failed, $"{wait} after {first} status reads, then {last}");
        });
        c.Run("a device that still settles when the wait's time runs out is late, not failed", () =>
        {
            var wait = With(_ => (true, HasProblem, 10u), _ => null, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForHidChild(Node, 3, 300, () => true));
            return (wait == DeviceOrchestrator.StartWait.TimedOut, wait.ToString());
        });
        // The queue is the hold's reason. A failure held for longer than any
        // fixed grace, then a start, ends the wait on the child, and the poll
        // at which the queue empties under a failure still showing ends it
        // as failed.
        // The queue empties at the status read that sees the start, so a
        // poll that reads the failure before 1200 ms and the queue after it
        // still finds the queue pending. The 15 s budget only bounds a hang:
        // the wait ends at the child, 1250 ms in.
        c.Run("a failed start held 1.2 s while an installation stays pending, then the child: the wait follows the queue", () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool failing = true;
            var wait = With(_ => (failing = sw.ElapsedMilliseconds < 1200) ? (true, HasProblem, 10u) : (true, Started, 0u),
                            _ => sw.ElapsedMilliseconds >= 1250 ? @"HID\HM_0003\1" : null, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForHidChild(Node, 3, 15_000),
                            _ => failing ? Pending : NonePending);
            long ms = sw.ElapsedMilliseconds;
            return (wait == DeviceOrchestrator.StartWait.Done && ms >= 1250, $"{wait} in {ms} ms");
        });
        c.Run("a failed start still showing when the installation queue empties ends the wait at that poll", () =>
        {
            int reads = 0;
            var wait = With(_ => { reads++; return (true, HasProblem, 10u); }, _ => null, _ => (0, 0, null, 0),
                            () => DeviceOrchestrator.WaitForHidChild(Node, 3, 10_000),
                            _ => reads < 6 ? Pending : NonePending);
            return (wait == DeviceOrchestrator.StartWait.Failed && reads == 6, $"{wait} after {reads} status reads");
        });
        // A held failure whose queued install fails moves to
        // CM_PROB_FAILED_INSTALL (28), or stays at CM_PROB_REINSTALL (18)
        // when Windows puts the install off. Neither is a failed start while
        // the wait runs, since a device being installed shows 28 too, and
        // neither device starts on its own, so the wait's end is the verdict.
        // At f977bb39 both ended as a timeout, and the create went on with a
        // device that never started.
        // The hold is the first poll's read, so the wait's own last read
        // sees the queued install's problem however few polls a slow
        // machine fits in 500 ms.
        foreach (uint after in new uint[] { 28, 18 })
            c.Run($"a held failed start whose queued install ends in problem {after} fails the create when the wait runs out", () =>
            {
                int reads = 0;
                var wait = With(_ => ++reads <= 1 ? (true, HasProblem, 10u) : (true, HasProblem, after), _ => null, _ => (0, 0, null, 0),
                                () => DeviceOrchestrator.WaitForHidChild(Node, 3, 500),
                                _ => reads <= 1 ? Pending : NonePending);
                var started = With(_ => (true, HasProblem, after), _ => @"HID\HM_0003\1", _ => (0, 0, null, 0),
                                   () => DeviceOrchestrator.WaitForDeviceStarted(@"HID\HM_0003\1", Node, 3, 300));
                return (wait == DeviceOrchestrator.StartWait.Failed && reads > 1 && started == DeviceOrchestrator.StartWait.Failed,
                        $"{wait} after {reads} status reads, the start wait {started}");
            });
        // The XUSB companion's three waits for its interface
        // (AwaitCompanionInterface), each followed by a restart.
        c.Run("a companion's failed start while an installation is pending does not fail the create, and the interface that then arrives ends the waits", () =>
        {
            var (waits, restarts, error) = Companion(w => w >= 2, w => w < 2 ? (true, HasProblem, 10u) : (true, Started, 0u), w => w < 2 ? Pending : NonePending);
            return (error == null && waits == 2 && restarts == 1, $"{waits} wait(s), {restarts} restart(s), {error?.Message ?? "no error"}");
        });
        c.Run("a companion's failed start with no installation pending fails the create at its first wait", () =>
        {
            var (waits, restarts, error) = Companion(_ => false, _ => (true, HasProblem, 10u), _ => NonePending);
            return (error != null && error.Message.Contains("problem code 10", StringComparison.Ordinal) && waits == 1 && restarts == 0,
                    $"{waits} wait(s), {restarts} restart(s), {error?.Message ?? "no error"}");
        });
        // The last wait's verdict reads the devnode as that wait left it,
        // before a third restart. At f977bb39 it read the devnode right after
        // that restart's CM_Enable_DevNode.
        c.Run("a companion's failed start that outlasts its three waits while an installation stays pending fails the create, read before a third restart", () =>
        {
            var (waits, restarts, error) = Companion(_ => false, _ => (true, HasProblem, 10u), _ => Pending);
            return (error != null && error.Message.Contains("problem code 10", StringComparison.Ordinal) && waits == 3 && restarts == 2,
                    $"{waits} wait(s), {restarts} restart(s), {error?.Message ?? "no error"}");
        });
        c.Run("a companion whose queued install ends in problem 28 fails the create at its last wait", () =>
        {
            var (waits, restarts, error) = Companion(_ => false, w => w < 2 ? (true, HasProblem, 10u) : (true, HasProblem, 28u), w => w < 2 ? Pending : NonePending);
            return (error != null && error.Message.Contains("problem code 28", StringComparison.Ordinal) && waits == 3 && restarts == 2,
                    $"{waits} wait(s), {restarts} restart(s), {error?.Message ?? "no error"}");
        });
        // A companion that shows no problem and never publishes its
        // interface lets the create go on, and step 7 logs the XInput slot
        // that never came.
        c.Run("a companion with no problem and no interface after three waits lets the create go on, restarted three times", () =>
        {
            var (waits, restarts, error) = Companion(_ => false, _ => (true, 0u, 0u), _ => NonePending);
            return (error == null && waits == 3 && restarts == 3, $"{waits} wait(s), {restarts} restart(s), {error?.Message ?? "no error"}");
        });
        // A value the driver could not read names the device's problem code
        // too, the record a live run keeps of what Windows saw. At fe9134b9
        // only a failure with no error word named it.
        c.Run("a failed start with the error word set names the value and the problem code", () =>
        {
            var error = With(_ => (true, HasProblem, 43u), _ => null, _ => (4, 4, new Version(2, 0, 0), 1), () => DeviceOrchestrator.StartError(Node, 3));
            return (error.Message.Contains("FeatureAnswers", StringComparison.Ordinal) && error.Message.Contains("problem code 43", StringComparison.Ordinal),
                    error.Message);
        });
        // A HID child that fails while its parent started is the device the
        // error names, with the child's code. At 65451b0c the error read
        // the parent alone and said "problem code 0".
        c.Run("a failed HID child under a started parent: the error names the child and its problem code", () =>
        {
            const string Child = @"HID\HIDCLASS\HM_0003&COL01\1";
            var withChild = typeof(DeviceOrchestrator).GetMethod("StartError", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
                new[] { typeof(string), typeof(int), typeof(string) });
            if (withChild == null) return (false, "StartError takes no child");
            var error = With(id => id == Child ? (true, HasProblem, 43u) : (true, Started, 0u), _ => Child, _ => (0, 0, null, 0),
                () => (Exception)withChild.Invoke(null, new object?[] { Node, 3, Child })!);
            return (error.Message.Contains(Child, StringComparison.Ordinal) && error.Message.Contains("problem code 43", StringComparison.Ordinal),
                    error.Message);
        });
        // The public wait keeps the form v1.12.0 had, so a caller built
        // against it still binds. At de87fa90 a third optional parameter
        // replaced it.
        c.Run("DeviceManager.WaitForHidChild keeps its (string, int) form beside the one with a failure test", () =>
        {
            var t = typeof(DeviceManager);
            bool old = t.GetMethod("WaitForHidChild", new[] { typeof(string), typeof(int) }) != null;
            bool now = t.GetMethod("WaitForHidChild", new[] { typeof(string), typeof(int), typeof(Func<bool>) }) != null;
            return (old && now, $"two-argument {old}, with a failure test {now}");
        });
        // The ROOT path's own wait for the HID child, inside
        // DeviceNodeCreator.CreateDeviceNode, ends on a failed start too.
        // At bde72499 it waited for a child alone, 5 s, before step 4 saw the
        // failure.
        c.Run("the ROOT path's wait for the HID child ends within one poll on a failed start", () =>
        {
            var wait = typeof(DeviceOrchestrator).GetField("RootChildWait", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                ?? throw new MissingMemberException("DeviceOrchestrator", "RootChildWait");
            var f = (Func<string, int, bool>)wait.GetValue(null)!;
            // One status read: the failure test ran and its first answer
            // ended the wait. None is a wait with no failure test, and more
            // are re-checks after the failure showed.
            int reads = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool child = With(_ => { reads++; return (true, HasProblem, 31u); }, _ => null, _ => (0, 0, null, 0), () => f(@"ROOT\HIDCLASS\HM_7777", 3));
            long ms = sw.ElapsedMilliseconds;
            return (!child && reads == 1, $"{child} after {reads} status read(s), {ms} ms");
        });
        // The XUSB companion's wait for its interface ends on a failed start
        // too. At e0c4d951 it waited 5 s three times, restarting the
        // companion between, and the create went on without the interface.
        c.Run("the XUSB companion's wait for its interface ends within one poll on a failed start", () =>
        {
            var wait = typeof(DeviceOrchestrator).GetField("CompanionInterfaceWait", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                ?? throw new MissingMemberException("DeviceOrchestrator", "CompanionInterfaceWait");
            var f = (Func<string, int, bool>)wait.GetValue(null)!;
            int reads = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool present = With(_ => { reads++; return (true, HasProblem, 43u); }, _ => null, _ => (0, 0, null, 0), () => f(@"SWD\HIDMAESTRO\HM_XUSB_7777", 3));
            long ms = sw.ElapsedMilliseconds;
            return (!present && reads == 1, $"{present} after {reads} status read(s), {ms} ms");
        });
        // The protocol check runs when the HID child is slow too. At
        // 6cf274b6 a create whose child did not appear within its 10 s wait
        // finished with no check, as b22324e did. With no child the driver
        // may not have written its half yet, so an empty section passes, and
        // a written range without 4 still fails the create.
        foreach (var (childSeen, min, max, ok) in new[] { (false, 5, 5, false), (false, 0, 0, true), (false, 4, 4, true), (true, 0, 0, false) })
            c.Run($"the start's protocol check with the child {(childSeen ? "seen" : "not seen")} and protocols {min} to {max} {(ok ? "passes" : "fails the create")}", () =>
            {
                var check = typeof(DeviceOrchestrator).GetMethod("CheckStartedDriver", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                    ?? throw new MissingMethodException("DeviceOrchestrator", "CheckStartedDriver");
                var p = ProfileDatabase.LoadEmbedded().All.First(x => x.Id == "heusinkveld-ultimate-pedals");
                Exception? e = null;
                With(_ => (true, Started, 0u), _ => null, _ => (max, min, max == 0 ? null : new Version(2, 0, 0), 0), () =>
                {
                    try { check.Invoke(null, check.GetParameters().Length == 3 ? new object[] { 3, Node, childSeen } : new object[] { 3, Node, childSeen, p }); }
                    catch (System.Reflection.TargetInvocationException x) { e = x.InnerException; }
                    return 0;
                });
                return (ok ? e == null : e is HMDriverVersionException, e == null ? "passed" : e.Message);
            });
        c.Run("a devnode still being installed (problem 28) does not end the wait, and its child ends it", () =>
        {
            int polls = 0;
            var wait = With(_ => (true, HasProblem, 28u), _ => ++polls >= 3 ? @"HID\HM_0003\1" : null, _ => (0, 0, null, 0), () =>
                DeviceOrchestrator.WaitForHidChild(Node, 3, 10_000));
            return (wait == DeviceOrchestrator.StartWait.Done && polls == 3, $"{wait} after {polls} polls");
        });
        c.Run("the HID child's wait ends on its parent driver's error word", () =>
        {
            var wait = With(id => id == Node ? (true, 0u, 0u) : (true, 0u, 0u), _ => null, _ => (4, 4, new Version(2, 0, 0), 2), () =>
                DeviceOrchestrator.WaitForDeviceStarted(@"HID\HM_0003\1", Node, 3, 10_000));
            return (wait == DeviceOrchestrator.StartWait.Failed, wait.ToString());
        });
        foreach (var (min, max, none, ok) in new[] { (3, 3, false, false), (5, 5, false, false), (4, 4, false, true), (4, 5, false, true),
                                                     (0, 0, false, false), (0, 0, true, true) })
            c.Run($"a started driver serving protocols {min} to {max}{(none ? ", with the HID child not seen" : "")} {(ok ? "passes" : "fails the create with HMDriverVersionException")}", () =>
            {
                Exception? e = null;
                With(_ => (true, Started, 0u), _ => null, _ => (max, min, max == 0 ? null : new Version(2, 0, 0), 0), () =>
                {
                    try { DeviceOrchestrator.CheckDriverHalf(3, Node, acceptNoSection: none); }
                    catch (Exception x) { e = x; }
                    return 0;
                });
                return (ok ? e == null : e is HMDriverVersionException v && v.Blockers.SequenceEqual(new[] { Node }),
                        e == null ? "passed" : $"{e.GetType().Name}: {e.Message}");
            });
    }

    /// <summary>Releasing the deploy lock closes the mutex handle too. Each
    /// create's gate and each InstallDriver open a new Mutex (Acquire), and
    /// at 517255dd the hold released it and left the handle to the
    /// finalizer. b22324e disposed it (using var mutex = Acquire()).</summary>
    static void LockHandle(Checks c)
    {
        c.Run("disposing the deploy lock's hold releases the mutex and closes its handle", () =>
        {
            var held = typeof(DriverDeploy.DeployMachine).GetNestedType("Held", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                ?? throw new MissingMemberException("DeployMachine", "Held");
            var m = new System.Threading.Mutex(false);
            m.WaitOne();
            var hold = (IDisposable)Activator.CreateInstance(held, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public, null, new object[] { new DriverDeploy.DeployLock(m) }, null)!;
            hold.Dispose();
            return (m.SafeWaitHandle.IsClosed, m.SafeWaitHandle.IsClosed ? "" : "the handle is still open");
        });
    }

    /// <summary>HMDriverVersionException is thrown for three things, and says
    /// which: a started driver that does not serve protocol 4, and a value
    /// the driver could not read. At
    /// dcf14ca2 it had no way to tell them apart, and its message told a
    /// program whose driver was newer to install this SDK's, which never
    /// replaces a newer one.</summary>
    static void Cases(Checks c)
    {
        static string Problem(Exception e) => Api.Prop(e, "Problem")!.ToString()!;
        Exception? Half(int min, int max, Version? version)
        {
            Exception? e = null;
            With(_ => (true, Started, 0u), _ => null, _ => (max, min, version, 0), () =>
            {
                try { DeviceOrchestrator.CheckDriverHalf(3, Node, acceptNoSection: false); }
                catch (Exception x) { e = x; }
                return 0;
            });
            return e;
        }
        // Decision (c): no create or install is refused for an older driver,
        // so the problem that named one is gone. At 7f6bf5b3 it was
        // HeldOlderDriver.
        c.Check("HMDriverVersionProblem names only the two start cases",
                Enum.GetNames(typeof(HMDriverVersionProblem)).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { "ProtocolNotServed", "ValueNotRead" }),
                string.Join(", ", Enum.GetNames(typeof(HMDriverVersionProblem))));
        c.Run("a value the driver could not read: Problem ValueNotRead, and Blockers the create's own device", () =>
        {
            var error = With(_ => (true, HasProblem, 10u), _ => null, _ => (4, 4, new Version(2, 0, 0), 1), () => DeviceOrchestrator.StartError(Node, 3));
            return (error is HMDriverVersionException v && Problem(v) == "ValueNotRead" && v.Blockers.SequenceEqual(new[] { Node }), $"{(error is HMDriverVersionException x ? Problem(x) : error.GetType().Name)}: {error.Message}");
        });
        // The advice to create the controller again only where that changes
        // the driver: on one older than this SDK's, which a program on an
        // older release set up. The next create marks the record for a new
        // install (DriverDeploy.RefreshRecord). InstallDriver installs
        // nothing for a record, so no text names it. At b92e3d0c each of the
        // three did.
        const string again = "Create the controller again";
        static bool NamesInstallDriver(Exception e) => e.Message.Contains("InstallDriver", StringComparison.Ordinal);
        foreach (var (name, version, wantAdvice) in new[] { ("a newer 3.0.0", new Version(3, 0, 0), false), ("this release's", new Version(2, 0, 0), false), ("an older release's", new Version(1, 99, 0), true) })
            c.Run($"a value {name} driver could not read: the message {(wantAdvice ? "asks" : "does not ask")} for another create", () =>
            {
                // This SDK's driver is the fake machine's, 2.0.0.
                var error = On(new FakeMachine(), () =>
                    With(_ => (true, HasProblem, 10u), _ => null, _ => (4, 4, version, 1), () => DeviceOrchestrator.StartError(Node, 3)));
                bool asks = error.Message.Contains(again, StringComparison.Ordinal);
                return (asks == wantAdvice && !NamesInstallDriver(error) && (wantAdvice || version.Major < 3 || error.Message.Contains("SDK of its release", StringComparison.Ordinal)), error.Message);
            });
        c.Run("a newer driver that dropped protocol 4: Problem ProtocolNotServed, and the message does not ask for another create", () =>
        {
            var e = Half(5, 5, new Version(3, 0, 0));
            return (e is HMDriverVersionException v && Problem(v) == "ProtocolNotServed" && !v.Message.Contains(again, StringComparison.Ordinal) && !NamesInstallDriver(v),
                    e == null ? "passed" : $"{e.Message}");
        });
        c.Run("an older driver that serves protocols 2 to 3: Problem ProtocolNotServed, and the message asks for another create", () =>
        {
            var e = Half(2, 3, new Version(1, 13, 0));
            return (e is HMDriverVersionException v && Problem(v) == "ProtocolNotServed" && v.Message.Contains(again, StringComparison.Ordinal) && !NamesInstallDriver(v),
                    e == null ? "passed" : $"{e.Message}");
        });
    }

    /// <summary>A create refused before it made a device, for a resource
    /// another program holds, takes back only what it wrote and never
    /// sweeps the devices on its index, which can be another program's. A
    /// start failure made a device, and its teardown stays.</summary>
    static void RefusedCreate(Checks c)
    {
        var f = typeof(DeviceOrchestrator).GetMethod("RefusedBeforeDevices", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        bool Refused(Exception e) => f == null ? throw new MissingMethodException("DeviceOrchestrator", "RefusedBeforeDevices") : (bool)f.Invoke(null, new object[] { e })!;
        c.Run("a resource another program holds is a refusal before any device", () =>
            (Refused(new HMResourceInUseException("held", "transport index 3", null)), ""));
        c.Run("a start failure is not: the create's own device is torn down", () =>
        {
            var error = With(_ => (true, HasProblem, 10u), _ => null, _ => (4, 4, new Version(2, 0, 0), 1), () => DeviceOrchestrator.StartError(Node, 3));
            return (!Refused(error), error.GetType().Name);
        });
    }
}
