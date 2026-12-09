/**
 * The command that opens `url` in the default browser. On Windows it is not cmd's `start`: cmd ends a command at
 * each `&`, so the browser got the authorization URL without its client_id and the redirect never came.
 */
export function browserCommand(platform: NodeJS.Platform, url: string): string[] {
  if (platform === 'darwin') return ['open', url];
  if (platform === 'win32') return ['rundll32', 'url.dll,FileProtocolHandler', url];
  return ['xdg-open', url];
}
