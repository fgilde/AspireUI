namespace AspireUI.Server.Services.ExternalApps;

/// <summary>A no for the caller. The message is a plain sentence that goes out as it is: nothing docker said, no secret.</summary>
public class ExternalAppRefused(int status, string code, string message) : Exception(message)
{
    public int Status => status;
    public string Code => code;
}
