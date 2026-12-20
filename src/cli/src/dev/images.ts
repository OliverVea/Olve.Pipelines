import { CliError } from '../errors';
import type { DevStep, Json } from './manifest';

const DIGEST = /^sha256:[0-9a-f]{64}$/;
// The OCI distribution spec's tag grammar.
const TAG = /^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$/;

const text = (o: { [key: string]: Json }, key: string) =>
  typeof o[key] === 'string' ? o[key] : undefined;

/** The image a step runs in, by the service's rule: its fixed image, or the image its `imageFrom` input names, pinned by digest. */
export function stepImage(step: DevStep, input: Json): string {
  if (step.imageFrom === undefined) return step.image;
  const key = step.imageFrom;
  const image =
    input !== null && typeof input === 'object' && !Array.isArray(input)
      ? input[key]
      : undefined;
  if (image === null || typeof image !== 'object' || Array.isArray(image))
    throw new CliError(`input '${key}' of step '${step.name}' is not an image`);
  const digest = text(image, 'digest');
  if (digest === undefined || !DIGEST.test(digest))
    throw new CliError(`input '${key}' of step '${step.name}' has no sha256 digest`);
  const repository = text(image, 'repository');
  if (!repository)
    throw new CliError(`input '${key}' of step '${step.name}' has no repository`);
  const tag = text(image, 'tag');
  return tag !== undefined && TAG.test(tag)
    ? `${repository}:${tag}@${digest}`
    : `${repository}@${digest}`;
}
