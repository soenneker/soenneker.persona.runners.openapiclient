using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Soenneker.Extensions.String;
using Soenneker.Git.Util.Abstract;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.Persona.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using Soenneker.Utils.Process.Abstract;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.File.Download.Abstract;
using System.Collections.Generic;
using System.Globalization;

namespace Soenneker.Persona.Runners.OpenApiClient.Utils;

///<inheritdoc cref="IFileOperationsUtil"/>
public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private static readonly Action<ILogger, string, Exception?> _fileDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted file: {FilePath}");
    private static readonly Action<ILogger, string, Exception?> _directoryDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted empty directory: {DirectoryPath}");

    private const string _personaOpenApiRepositoryUrl = "https://github.com/persona-id/persona-openapi";
    private const string _personaOpenApiDefaultDocumentName = "openapi-bundled.json";

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IConfiguration _configuration;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IProcessUtil _processUtil;
    private readonly IKiotaUtil _kiotaUtil;
    private readonly IFileDownloadUtil _fileDownloadUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IOpenApiFixer _openApiFixer;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IConfiguration configuration, IGitUtil gitUtil, IDotnetUtil dotnetUtil,
        IProcessUtil processUtil, IFileDownloadUtil fileDownloadUtil, IFileUtil fileUtil, IDirectoryUtil directoryUtil, IKiotaUtil kiotaUtil, IOpenApiFixer openApiFixer)
    {
        _logger = logger;
        _configuration = configuration;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _processUtil = processUtil;
        _kiotaUtil = kiotaUtil;
        _fileDownloadUtil = fileDownloadUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _openApiFixer = openApiFixer;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string gitDirectory = await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}",
            cancellationToken: cancellationToken);

        string targetFilePath = Path.Combine(gitDirectory, "openapi.json");

        await _fileUtil.DeleteIfExists(targetFilePath, cancellationToken: cancellationToken);

        string openApiDocumentUrl = await GetOpenApiDocumentUrl(cancellationToken);

        string? filePath = await _fileDownloadUtil.Download(openApiDocumentUrl, targetFilePath, fileExtension: ".json", cancellationToken: cancellationToken);

        if (string.IsNullOrWhiteSpace(filePath))
            throw new InvalidOperationException("Persona OpenAPI document download did not produce a file.");

        string fixedFilePath = Path.Combine(gitDirectory, "fixed.json");

        await _openApiFixer.Fix(filePath, fixedFilePath, cancellationToken);

        await _kiotaUtil.EnsureInstalled(cancellationToken);

        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);

        await DeleteAllExceptCsproj(srcDirectory, cancellationToken);

        await _kiotaUtil.Generate(fixedFilePath, "PersonaOpenApiClient", Constants.Library, gitDirectory, cancellationToken).NoSync();
        await _openApiFixer.SanitizeGeneratedEnumMembers(srcDirectory, cancellationToken).NoSync();

        await BuildAndPush(gitDirectory, srcDirectory, cancellationToken)
            .NoSync();
    }

    private async ValueTask<string> GetOpenApiDocumentUrl(CancellationToken cancellationToken)
    {
        string? configuredOpenApiDocumentUrl = _configuration["Persona:ClientGenerationUrl"];

        if (!string.IsNullOrWhiteSpace(configuredOpenApiDocumentUrl))
        {
            _logger.LogInformation("Using configured Persona OpenAPI document URL: {OpenApiDocumentUrl}", configuredOpenApiDocumentUrl);
            return configuredOpenApiDocumentUrl;
        }

        string latestFolder = await GetLatestOpenApiFolder(cancellationToken);
        string openApiDocumentUrl = $"https://raw.githubusercontent.com/persona-id/persona-openapi/main/{latestFolder}/{_personaOpenApiDefaultDocumentName}";

        _logger.LogInformation("Resolved latest Persona OpenAPI document URL: {OpenApiDocumentUrl}", openApiDocumentUrl);

        return openApiDocumentUrl;
    }

    private async ValueTask<string> GetLatestOpenApiFolder(CancellationToken cancellationToken)
    {
        string repositoryDirectory = await _gitUtil.CloneToTempDirectory(_personaOpenApiRepositoryUrl, cancellationToken: cancellationToken);

        List<string> directories = await _directoryUtil.GetAllDirectories(repositoryDirectory, cancellationToken);

        return SelectLatestFolder(directories)
            ?? throw new InvalidOperationException("Could not resolve the latest Persona OpenAPI folder from the cloned repository.");
    }

    private static string? SelectLatestFolder(List<string> directories)
    {
        ReadOnlySpan<char> latest = default;
        foreach (string directory in directories)
        {
            ReadOnlySpan<char> name = Path.GetFileName(directory.AsSpan());
            if (name.Length != 10 || name[4] != '-' || name[7] != '-')
                continue;

            // Ignore unrelated folders while retaining errors for malformed calendar dates.
            if (!char.IsDigit(name[0]) || !char.IsDigit(name[1]) || !char.IsDigit(name[2]) || !char.IsDigit(name[3]) ||
                !char.IsDigit(name[5]) || !char.IsDigit(name[6]) || !char.IsDigit(name[8]) || !char.IsDigit(name[9]))
                continue;

            _ = DateOnly.ParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (name.SequenceCompareTo(latest) > 0)
                latest = name;
        }

        return latest.IsEmpty ? null : latest.ToString();
    }

    /// <summary>
    /// Deletes all except csproj.
    /// </summary>
    /// <param name="directoryPath">The directory path.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask DeleteAllExceptCsproj(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (!(await _directoryUtil.Exists(directoryPath, cancellationToken)))
        {
            _logger.LogWarning("Directory does not exist: {DirectoryPath}", directoryPath);
            return;
        }

        try
        {
            // Delete all files except .csproj
            List<string> files = await _directoryUtil.GetFilesByExtension(directoryPath, "", true, cancellationToken);
            foreach (string file in files)
            {
                if (!file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await _fileUtil.Delete(file, ignoreMissing: true, log: false, cancellationToken);
                        _fileDeleted(_logger, file, null);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to delete file: {FilePath}", file);
                    }
                }
            }

            // Delete all empty subdirectories
            List<string> dirs = await _directoryUtil.GetAllDirectoriesRecursively(directoryPath, cancellationToken);
            // Process children before parents without allocating LINQ sorting buffers.
            dirs.Sort(static (left, right) => right.Length.CompareTo(left.Length));
            foreach (string dir in dirs)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        await _directoryUtil.Delete(dir, cancellationToken);
                        _directoryDeleted(_logger, dir, null);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to delete directory: {DirectoryPath}", dir);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while cleaning the directory: {DirectoryPath}", directoryPath);
        }
    }

    private async ValueTask BuildAndPush(string gitDirectory, string srcDirectory, CancellationToken cancellationToken)
    {
        string projFilePath = Path.Combine(srcDirectory, Constants.Library + ".csproj");

        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", restore: true, cancellationToken: cancellationToken);

        if (!successful)
        {
            _logger.LogError("Build was not successful, exiting...");
            return;
        }

        string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");

        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(gitDirectory, $"Update {Constants.Library}", gitHubToken, name, email, cancellationToken);
    }
}