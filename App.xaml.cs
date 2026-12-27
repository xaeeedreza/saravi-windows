using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace SaraviWindows;

public partial class App : Application
{
    static App()
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(OpenCvSharp.Cv2).Assembly, (libraryName, assembly, searchPath) =>
            {
                if (libraryName.Equals("OpenCvSharpExtern", StringComparison.OrdinalIgnoreCase))
                {
                    string baseDir = AppContext.BaseDirectory;
                    string[] candidates =
                    {
                        Path.Combine(baseDir, "OpenCvSharpExtern.dll"),
                        Path.Combine(baseDir, "runtimes", "win-x64", "native", "OpenCvSharpExtern.dll"),
                        Path.Combine(Environment.CurrentDirectory, "OpenCvSharpExtern.dll")
                    };
                    foreach (string path in candidates)
                    {
                        if (File.Exists(path) && NativeLibrary.TryLoad(path, out IntPtr handle))
                            return handle;
                    }
                }
                NativeLibrary.TryLoad(libraryName, assembly, searchPath, out IntPtr fallback);
                return fallback;
            });
        }
        catch
        {
        }
    }
}
