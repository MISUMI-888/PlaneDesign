using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Aero;

/// <summary>
/// 計算済み大気物性（密度・動粘度および手動上書き有無）。
/// </summary>
public sealed record AtmosphereProperties(
    double TemperatureC,
    double PressureHpa,
    double DensityKgM3,
    double KinematicViscosityM2S,
    bool IsDensityOverridden,
    bool IsViscosityOverridden);

/// <summary>
/// 気温・大気圧から乾燥空気の密度および動粘度を算出する純粋関数群。
/// </summary>
public static class AtmosphereModel
{
    private const double KelvinOffset = 273.15;
    private const double HpaToPa = 100.0;
    private const double DryAirGasConstantJPerKgK = 287.058;
    private const double SutherlandCoefficientB = 1.458e-6;
    private const double SutherlandTemperatureK = 110.4;

    public static AtmosphereProperties Compute(AeroEnvironmentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();

        var temperatureK = settings.TemperatureC + KelvinOffset;
        var pressurePa = settings.PressureHpa * HpaToPa;

        var computedDensity = pressurePa / (DryAirGasConstantJPerKgK * temperatureK);
        var density = settings.DensityOverrideKgM3 ?? computedDensity;

        var dynamicViscosity = SutherlandCoefficientB * Math.Pow(temperatureK, 1.5)
            / (temperatureK + SutherlandTemperatureK);
        var computedKinematicViscosity = dynamicViscosity / density;
        var kinematicViscosity = settings.KinematicViscosityOverrideM2S ?? computedKinematicViscosity;

        return new AtmosphereProperties(
            TemperatureC: settings.TemperatureC,
            PressureHpa: settings.PressureHpa,
            DensityKgM3: density,
            KinematicViscosityM2S: kinematicViscosity,
            IsDensityOverridden: settings.DensityOverrideKgM3.HasValue,
            IsViscosityOverridden: settings.KinematicViscosityOverrideM2S.HasValue);
    }
}
