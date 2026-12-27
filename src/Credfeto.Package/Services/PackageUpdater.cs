using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Credfeto.Extensions.Linq;
using Credfeto.Package.Exceptions;
using Credfeto.Package.Services.LoggingExtensions;
using Microsoft.Extensions.Logging;
using NonBlocking;
using NuGet.Versioning;

namespace Credfeto.Package.Services;

public sealed class PackageUpdater : IPackageUpdater
{
    private readonly ILogger<PackageUpdater> _logger;
    private readonly IPackageCache _packageCache;
    private readonly IPackageRegistry _packageRegistry;
    private readonly IProjectLoader _projectLoader;

    public PackageUpdater(
        IProjectLoader projectLoader,
        IPackageRegistry packageRegistry,
        IPackageCache packageCache,
        ILogger<PackageUpdater> logger
    )
    {
        this._projectLoader = projectLoader;
        this._packageRegistry = packageRegistry;
        this._packageCache = packageCache;
        this._logger = logger;
    }

    public async ValueTask<IReadOnlyList<PackageVersion>> UpdateAsync(
        string basePath,
        PackageUpdateConfiguration configuration,
        IReadOnlyList<string> packageSources,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<IProject> projects = await this.FindProjectsAsync(
            basePath: basePath,
            cancellationToken: cancellationToken
        );

        ConcurrentDictionary<string, ConcurrentDictionary<IProject, NuGetVersion>> projectsByPackage =
            FindMatchingPackages(configuration: configuration, projects: projects);

        if (projectsByPackage.Count == 0)
        {
            this._logger.NoMatchingPackagesInstalled();

            return [];
        }

        IReadOnlyList<string> packageIds = [.. projectsByPackage.Keys];

        IReadOnlyList<PackageVersion> matching = await this.ResolveMatchingVersionsAsync(
            packageIds: packageIds,
            packageSources: packageSources,
            cancellationToken: cancellationToken
        );

        if (matching.Count == 0)
        {
            return [];
        }

        ConcurrentDictionary<string, NuGetVersion> updated = new(StringComparer.OrdinalIgnoreCase);

        int updates = this.UpdateProjects(matching: matching, projectsByPackage: projectsByPackage, updated: updated);

        if (updates == 0)
        {
            this._logger.AllInstalledPackagesAreUpToDate();

            return [];
        }

        await this.SaveChangesAsync(projects: projects, cancellationToken: cancellationToken);

        return [.. updated.Select(p => new PackageVersion(packageId: p.Key, version: p.Value))];
    }

    private async ValueTask<IReadOnlyList<PackageVersion>> ResolveMatchingVersionsAsync(
        IReadOnlyList<string> packageIds,
        IReadOnlyList<string> packageSources,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<PackageVersion> cachedVersions = this._packageCache.GetVersions(packageIds);

        if (cachedVersions.Count == 0)
        {
            IReadOnlyList<PackageVersion> matching = await this._packageRegistry.FindPackagesAsync(
                packageIds: packageIds,
                packageSources: packageSources,
                cancellationToken: cancellationToken
            );

            if (matching is [])
            {
                this._logger.NoMatchingPackagesInEventSource();

                return [];
            }

            this._packageCache.SetVersions(matching);

            return matching;
        }

        if (cachedVersions.Count == packageIds.Count)
        {
            return cachedVersions;
        }

        HashSet<string> cachedPackageIds = new(
            cachedVersions.Select(cached => cached.PackageId),
            StringComparer.OrdinalIgnoreCase
        );
        IReadOnlyList<string> missingPackageIds =
        [
            .. packageIds.Where(packageId => !cachedPackageIds.Contains(packageId)),
        ];

        IReadOnlyList<PackageVersion> fetched = await this._packageRegistry.FindPackagesAsync(
            packageIds: missingPackageIds,
            packageSources: packageSources,
            cancellationToken: cancellationToken
        );

        if (fetched is not [])
        {
            this._packageCache.SetVersions(fetched);
        }

        return [.. cachedVersions, .. fetched];
    }

    private async ValueTask SaveChangesAsync(IReadOnlyList<IProject> projects, CancellationToken cancellationToken)
    {
        foreach (IProject project in projects.Where(project => project.Changed))
        {
            this._logger.SavingProject(project.FileName);
            await project.SaveAsync(cancellationToken);
        }
    }

    private int UpdateProjects(
        IReadOnlyList<PackageVersion> matching,
        ConcurrentDictionary<string, ConcurrentDictionary<IProject, NuGetVersion>> projectsByPackage,
        ConcurrentDictionary<string, NuGetVersion> updated
    )
    {
        int updates = 0;

        foreach (PackageVersion packageVersion in matching)
        {
            if (
                !projectsByPackage.TryGetValue(
                    key: packageVersion.PackageId,
                    out ConcurrentDictionary<IProject, NuGetVersion>? projectsToUpdate
                )
            )
            {
                continue;
            }

            foreach ((IProject project, NuGetVersion version) in projectsToUpdate)
            {
                if (packageVersion.Version > version)
                {
                    this._logger.UpdatingPackageInProject(
                        packageId: packageVersion.PackageId,
                        existing: version,
                        version: packageVersion.Version,
                        fileName: project.FileName
                    );

                    if (!project.UpdatePackage(packageVersion))
                    {
                        this._logger.FailedUpdatePackageInProject(
                            packageId: packageVersion.PackageId,
                            existing: version,
                            version: packageVersion.Version,
                            fileName: project.FileName
                        );

                        throw new UpdateFailedException(
                            $"Attempted update {packageVersion.PackageId} from {version} to {packageVersion.Version} in {project.FileName} failed."
                        );
                    }

                    ++updates;

                    updated.TryAdd(key: packageVersion.PackageId, value: packageVersion.Version);
                }
            }
        }

        return updates;
    }

    private static ConcurrentDictionary<string, ConcurrentDictionary<IProject, NuGetVersion>> FindMatchingPackages(
        PackageUpdateConfiguration configuration,
        IReadOnlyList<IProject> projects
    )
    {
        ConcurrentDictionary<string, ConcurrentDictionary<IProject, NuGetVersion>> projectsByPackage = new(
            StringComparer.OrdinalIgnoreCase
        );

        foreach (IProject project in projects)
        {
            foreach (
                PackageVersion package in project.Packages.Where(package =>
                    IsMatchingPackage(configuration: configuration, package: package)
                )
            )
            {
                ConcurrentDictionary<IProject, NuGetVersion> projectPackage = projectsByPackage.GetOrAdd(
                    package.PackageId.ToLowerInvariant(),
                    new ConcurrentDictionary<IProject, NuGetVersion>()
                );
                projectPackage.TryAdd(key: project, value: package.Version);
            }
        }

        return projectsByPackage;
    }

    private static bool IsMatchingPackage(PackageUpdateConfiguration configuration, PackageVersion package)
    {
        return configuration.PackageMatch.IsMatchingPackage(package)
            && !configuration.ExcludedPackages.Any(x => x.IsMatchingPackage(package));
    }

    private async ValueTask<IReadOnlyList<IProject>> FindProjectsAsync(
        string basePath,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<string> projectFileNames = FindProjectFileNames(basePath);

        IReadOnlyList<IProject?> loadedProjects = await Task.WhenAll(
            projectFileNames.Select(fileName =>
                this.LoadOneProjectAsync(fileName: fileName, cancellationToken: cancellationToken)
            )
        );

        return [.. loadedProjects.RemoveNulls()];
    }

    private Task<IProject?> LoadOneProjectAsync(string fileName, in CancellationToken cancellationToken)
    {
        return this._projectLoader.LoadAsync(path: fileName, cancellationToken: cancellationToken).AsTask();
    }

    private static IReadOnlyList<string> FindProjectFileNames(string folder)
    {
        return
        [
            .. Directory.EnumerateFiles(
                path: folder,
                searchPattern: "*.csproj",
                searchOption: SearchOption.AllDirectories
            ),
        ];
    }
}
