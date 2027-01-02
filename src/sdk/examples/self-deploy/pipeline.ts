// Fixture: the shape of Olve.Pipelines' own self-deploy (build → test → beta → prod → publish CLI).
// Steps are offline fakes so the SDK tests can build and run every step locally.
import { pipeline } from '@olivervea/pipelines';
import * as M from './models';
import { build } from './steps/build';
import { checkout } from './steps/checkout';
import { deployBeta } from './steps/deploy-beta';
import { deployProd } from './steps/deploy-prod';
import { publishCli } from './steps/publish-cli';
import { summary } from './steps/summary';
import { test } from './steps/test';

export default pipeline({
  name: 'Olve.Pipelines',
  description: 'Build, deploy beta then prod, publish the pl CLI.',
  input: M.DeployRequest,
})
  .onPush((e) => ({
    repo: e.repository.full_name,
    sha: e.after,
    deployTo: e.ref === 'refs/heads/main' ? 'prod' : 'beta',
  }))
  .stage([checkout, (from) => ({ repo: from.input.repo, sha: from.input.sha })])
  .stage(build, test) // both matched by model (Source)
  .stage(deployBeta) // BuildArtifact from build
  .when({ deployTo: 'prod' }, (p) =>
    p.stage(deployProd).when({ publishCli: true }, (p) => p.stage(publishCli)),
  ) // ProdDeployment is definite inside the block
  .stage(summary); // prod/cli maybe-available → optional()
