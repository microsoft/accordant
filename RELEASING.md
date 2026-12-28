# Releasing Accordant

Release packages are built and signed by the maintainers, attached to a GitHub Release, and
published to nuget.org by [`publish-nuget.yml`](.github/workflows/publish-nuget.yml). nuget.org
[Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) gives the workflow
a short-lived API key, so no long-lived key is stored anywhere.

## Release steps

1. **Bump the version** in all three places and merge to `main`:
   - `Directory.Build.props` (`<Version>`)
   - `nuget/Microsoft.Accordant.nuspec` (`<version>`)
   - `nuget/Microsoft.Accordant.Cli.nuspec` (`<version>`)
2. **Tag the merge commit** and push the tag:
   ```powershell
   git tag v0.1.8 <commit>
   git push origin v0.1.8
   ```
3. **Build and sign the packages** from the tag. A maintainer then attaches the signed `.nupkg` files to
   a draft GitHub Release for that tag.
4. **Review the draft** at https://github.com/microsoft/accordant/releases, edit the notes if
   needed, and click **Publish release**.
5. **Approve the `Publish to nuget.org` run** in the Actions tab. It checks that the attached packages
   match the tag and are signed, then pushes them to nuget.org. To retry a failed push, run the workflow
   manually and pick the release tag under **Use workflow from**. Packages that were already pushed are
   skipped.

## One-time setup

- **GitHub environment `nuget-release`** (repo Settings → Environments):
  - Required reviewers: the people allowed to approve releases.
  - Deployment branches and tags: tag rule `v*`.
  - Environment variable `NUGET_USER`: the nuget.org username (profile name, not email) of the
    person who created the Trusted Publishing policy.
- **nuget.org Trusted Publishing policy** (nuget.org → your username → Trusted Publishing), created
  by a long-term maintainer who owns the `Microsoft.Accordant` and `Microsoft.Accordant.Cli`
  packages, either personally or through a nuget.org organization:
  - Repository owner `microsoft`, repository `accordant`.
  - Workflow file `publish-nuget.yml`, environment `nuget-release`.

A policy stops working if its owner loses ownership of the packages, or if the person who created an
organization-owned policy leaves that organization. When maintainers change, the new maintainer
should create a new policy and update `NUGET_USER`.