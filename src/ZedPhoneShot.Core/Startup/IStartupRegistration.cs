namespace ZedPhoneShot.Core.Startup;

/// <summary>"Start with Windows" for the current user.</summary>
public interface IStartupRegistration
{
    /// <summary>
    /// Makes the registration match <paramref name="enabled"/>, pointing at <paramref name="executablePath"/>,
    /// which also repairs an entry left behind when the app moved. Returns false if it could not be changed.
    /// </summary>
    bool Apply(bool enabled, string executablePath);
}
