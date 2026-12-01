using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

internal sealed class ImportSystemUia : ITypeLibImporterNotifySink {
    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void LoadTypeLibEx(string path, int kind, out ITypeLib library);
    public void ReportEvent(ImporterEventKind kind, int code, string message) { }
    public Assembly ResolveRef(object library) { return null; }
    static void Main() {
        ITypeLib library;
        LoadTypeLibEx(System.IO.Path.Combine(Environment.SystemDirectory, "UIAutomationCore.dll"), 2, out library);
        const string name = "WindowsUia.dll";
        new TypeLibConverter().ConvertTypeLibToAssembly(library, name,
            TypeLibImporterFlags.None, new ImportSystemUia(), null, null, "WinUia", null).Save(name);
    }
}
