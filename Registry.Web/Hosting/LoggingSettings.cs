using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Configuration;

namespace Registry.Web.Hosting;

/// <summary>
/// The <c>Serilog</c> section of a settings file, checked before a host builds its logger. Serilog loads each
/// assembly that <c>Serilog:Using</c> names when the logger is built, and an assembly this Registry does not ship
/// ends the start with a bare "could not load file or assembly" before anything else runs. <c>--check</c> and
/// the start read the same list (<see cref="Validate"/>), so a settings file that names one fails the check with
/// the name, and the start says which setting to change.
/// </summary>
internal static class LoggingSettings
{
    private const string UsingSection = "Serilog:Using";

    /// <summary>The errors of <paramref name="configuration"/>'s <c>Serilog</c> section; empty when it is valid.</summary>
    public static IReadOnlyList<string> Validate(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return configuration.GetSection(UsingSection).GetChildren()
            .Select(child => child.Value)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Where(name => !IsShipped(name!))
            .Select(name => $"{UsingSection} names {name}, which this Registry does not ship: remove it, and " +
                            $"the Serilog:WriteTo or Serilog:Enrich entries that use it")
            .ToList();
    }

    /// <summary>
    /// Throws when <see cref="Validate"/> finds errors: the start's message names the setting instead of the
    /// assembly loader's.
    /// </summary>
    public static void EnsureValid(IConfiguration configuration)
    {
        var errors = Validate(configuration);
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join("; ", errors));
    }

    private static bool IsShipped(string assemblyName)
    {
        try
        {
            Assembly.Load(new AssemblyName(assemblyName));
            return true;
        }
        catch (IOException)
        {
            // FileNotFoundException (not shipped) and FileLoadException (an invalid name, or a version that does not load)
            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}
