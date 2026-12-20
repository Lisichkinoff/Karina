using System.Reflection;
using System.Runtime.Versioning;
[assembly: TargetFramework(".NETFramework,Version=v4.8")]
[assembly: AssemblyTitle("Karina")]
[assembly: AssemblyDescription("Экран Android и iPhone на ПК через USB и Wi-Fi")]
[assembly: AssemblyProduct("Karina")]
[assembly: AssemblyCompany("Karina")]
[assembly: AssemblyVersion(Karina.AppVersion.Number + ".0")]
[assembly: AssemblyFileVersion(Karina.AppVersion.Number + ".0")]
[assembly: AssemblyInformationalVersion(Karina.AppVersion.Number)]

namespace Karina
{
    internal static class AppVersion
    {
        internal const string Number = "0.12.1";
    }
}
