// The list of third-party components that ship with Vinette (THIRD-PARTY-LICENSES.md). Pure: tested in third-party.test.mjs,
// written and checked by check-licenses.mjs (`make third-party-licenses` rewrites the file).

const HEADER = `# Third-party licenses

Vinette is licensed under the Apache License 2.0 (see [LICENSE](LICENSE) and [NOTICE](NOTICE)). It ships with the third-party components below
(NuGet packages of the application, npm packages bundled into the front end), each under its own license.
The list is made by \`make third-party-licenses\` from the dependencies as they are resolved and is checked in CI, so it is never out of date.
Components that are only used to build and test Vinette are not listed. The .NET runtime in the container image is Microsoft's own distribution (MIT).

`;

/** @param {{ ecosystem: string, name: string, version: string, license: string }[]} shipped */
export function renderThirdParty(shipped) {
  const unique = new Map();
  for (const d of shipped) unique.set(`${d.ecosystem}\u0000${d.name.toLowerCase()}\u0000${d.version}`, d);
  const rows = [...unique.values()].sort(
    (a, b) => a.ecosystem.localeCompare(b.ecosystem) || a.name.localeCompare(b.name, 'en') || a.version.localeCompare(b.version, 'en', { numeric: true }),
  );
  const label = { nuget: 'NuGet', npm: 'npm' };
  const lines = ['| Ecosystem | Package | Version | License |', '| --- | --- | --- | --- |'];
  for (const d of rows) lines.push(`| ${label[d.ecosystem] ?? d.ecosystem} | ${d.name} | ${d.version} | ${d.license} |`);
  return `${HEADER}${lines.join('\n')}\n`;
}
