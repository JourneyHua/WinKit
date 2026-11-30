using IntegrationProbe;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var passed = 0;
        MutationSetterFixture.Verify((condition, description) =>
        {
            if (!condition) throw new InvalidOperationException(description);
            passed++;
            Console.WriteLine("PASS " + description);
        });
        Console.WriteLine($"MutationSetterProbe: {passed} checks passed; real registry/network/driver/process writes: 0.");
    }
}
