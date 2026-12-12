import { rm } from 'node:fs/promises';
import tailwind from 'bun-plugin-tailwind';

// dist/ is embedded into FreeLLMAPI.Launcher.exe by ../WebUi.targets.
// Bun inlines the Manrope and JetBrains Mono fonts as data: URLs, which the host's CSP permits for fonts only;
// scripts and stylesheets stay separate files because inline code is blocked.
// Absolute paths: on Windows, Bun's recursive rm of a relative path can report success without deleting anything.
const outdir = `${import.meta.dir}/dist`;
await rm(outdir, { recursive: true, force: true });
const result = await Bun.build({
  entrypoints: [`${import.meta.dir}/index.html`],
  outdir,
  publicPath: '/', // Absolute asset URLs keep working when index.html is served for /controls, /log and /tray.
  minify: true,
  plugins: [tailwind],
  define: { 'process.env.NODE_ENV': '"production"' },
});
if (!result.success) {
  for (const message of result.logs) console.error(message);
  process.exit(1);
}
for (const output of result.outputs) console.log(`${output.path}  ${(output.size / 1024).toFixed(1)} kB`);
