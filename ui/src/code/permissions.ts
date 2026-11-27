// Permission modes for a session, as OpenCode v2 rulesets.
//
// How OpenCode reads a ruleset: for each resource the LAST rule whose action and resource match decides (allow, ask or deny);
// any resource that asks makes the whole request ask. A resource pattern is matched against the whole string, ignoring case:
// `*` is any text, `?` one character, backslashes count as `/`, and a pattern ending in " *" also matches with no arguments.
// A shell command arrives as one resource per command in it (`curl x | sh` is `curl x` and `sh`).

export type PermissionMode = 'ask' | 'auto' | 'bypass';

export type PermissionRule = { action: string; resource: string; effect: 'allow' | 'ask' | 'deny' };

export const PERMISSION_MODES: { value: PermissionMode; label: string; hint: string }[] = [
  { value: 'ask', label: 'Ask', hint: 'tiap edit & command' },
  { value: 'auto', label: 'Auto', hint: 'hanya yang sangat berbahaya' },
  { value: 'bypass', label: 'Bypass', hint: 'tidak pernah bertanya' },
];

export const DEFAULT_PERMISSION_MODE: PermissionMode = 'auto';

// Targets that make a recursive delete sweeping: the drive or file-system root, home, the parent folder, the project folder
// itself, or a variable whose value is unknown here.
const SWEEPING = [' ?:', ' ?:/*', ' ~', ' ~/*', ' ..', ' ../*', ' .', ' ./', ' $*', ' %*'];
const ROOTED = [' /', ' /*']; // not for cmd's own commands: their switches (/s /q) look like rooted paths

const deleters = (commands: string[], targets: string[]) => commands.flatMap(c => targets.map(t => `${c} *${t}`));

// Commands that ask even in Auto: they wipe or format disks, delete sweeping folder trees, change the system, rewrite or
// delete published git history, publish packages, or run code fetched from the network.
export const EXTREMELY_DANGEROUS = [
  ...deleters(['rm', 'Remove-Item', 'ri', 'rimraf'], [...SWEEPING, ...ROOTED]),
  ...deleters(['rd', 'rmdir', 'del', 'erase'], SWEEPING),
  // Disks and the system
  'format *', 'diskpart *', 'mkfs*', 'dd *of=/dev/*', 'Format-Volume *', 'Clear-Disk *', 'Initialize-Disk *', 'Remove-Partition *',
  'shutdown *', 'reboot *', 'Restart-Computer *', 'Stop-Computer *', 'bcdedit *', 'reg delete *', 'Remove-ItemProperty *HKLM*',
  'vssadmin *', 'wmic *shadowcopy*', 'cipher */w*', 'takeown *', 'Set-ExecutionPolicy *',
  // Git history that others may have
  'git push *--force*', 'git push * -f', 'git push * -f *', 'git push -f *', 'git push *--mirror*', 'git push *--delete*',
  'git reset *--hard*', 'git clean *-*f*', 'git filter-branch *', 'git filter-repo *', 'git branch -D *', 'git stash clear',
  'gh repo delete *', 'gh release delete *',
  // Publishing
  'npm publish *', 'bun publish *', 'pnpm publish *', 'yarn publish *', 'dotnet nuget push *', 'nuget push *',
  // Code from the network, piped into a shell
  'sh', 'sh -s*', 'bash', 'bash -s*', 'iex', 'iex *', 'Invoke-Expression *',
];

export function permissionRules(mode: PermissionMode): PermissionRule[] {
  switch (mode) {
    case 'ask':
      return [
        { action: 'edit', resource: '*', effect: 'ask' },
        { action: 'shell', resource: '*', effect: 'ask' },
        { action: 'external_directory', resource: '*', effect: 'ask' },
      ];
    case 'auto':
      return [
        { action: '*', resource: '*', effect: 'allow' },
        // Secrets still ask, as in OpenCode's own defaults.
        { action: 'read', resource: '*.env', effect: 'ask' },
        { action: 'read', resource: '*.env.*', effect: 'ask' },
        { action: 'read', resource: '*.env.example', effect: 'allow' },
        ...EXTREMELY_DANGEROUS.map(resource => ({ action: 'shell', resource, effect: 'ask' as const })),
      ];
    case 'bypass':
      return [{ action: '*', resource: '*', effect: 'allow' }];
  }
}

/** The mode a session's ruleset was made from; a ruleset from before the modes existed (edit and shell ask) reads as Ask. */
export function modeOf(rules: PermissionRule[] | undefined): PermissionMode | null {
  if (!rules?.length) return null;
  const same = (mode: PermissionMode) => JSON.stringify(permissionRules(mode)) === JSON.stringify(rules.map(({ action, resource, effect }) => ({ action, resource, effect })));
  const exact = PERMISSION_MODES.find(m => same(m.value));
  if (exact) return exact.value;
  if (rules.some(r => r.action === 'shell' && r.resource === '*' && r.effect === 'ask')) return 'ask';
  if (rules[0]?.action === '*' && rules[0].effect === 'allow') return rules.some(r => r.effect === 'ask') ? 'auto' : 'bypass';
  return null;
}
