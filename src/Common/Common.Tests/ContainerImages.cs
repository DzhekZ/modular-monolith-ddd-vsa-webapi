namespace Common.Tests;

/// <summary>
/// Container images shared by more than one test project. Renovate bumps the tags here
/// (the regex manager in renovate.json), so keep each one a plain "name:tag" constant.
/// </summary>
public static class ContainerImages
{
    public const string Postgres = "postgres:19-alpine";
}
