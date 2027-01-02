// Fixture pipeline for Olve.Pipelines v2, NOT a real deploy. Bound on beta (path .pipelines-test, polling off):
// the deployer's beta-test reconciles it and runs it at each commit (manual trigger).
//
//   hello ─┬─ count ─┐
//          └─ echo   ├─ send-signals ─┬─ called-back (callback input, asked for by its preflight)
//                    │                └─ polled (poll input, linking to the status while it waits)
//                    ├─ when(mode = normal): last
//                    ┘     └─ when(target ∈ beta, prod): deploy-beta
//                            └─ when(target = prod): deploy-prod
//                               └─ when(smoke, mode = normal): smoke
//   select(notify.channel): none | log: notify-log | webhook: notify-webhook
//   onFailure: log-failure (mode = fail makes echo throw)
// Four images (alpine, debian, busybox) exercise the bundled loader; hello → count passes a file ref.
// target=prod runs are for the rollback race tests: deploy-prod is slow (60 s, 20 s to stop when cancelled) and
// smoke times out on purpose. The deployer's beta-test runs target=beta, which reaches neither.
import { pipeline } from "@olivervea/pipelines";
import * as M from "./models";
import { NOTIFY } from "./shared";
import { calledBack } from "./steps/called-back";
import { count } from "./steps/count";
import { deployBeta } from "./steps/deploy-beta";
import { deployProd } from "./steps/deploy-prod";
import { echo } from "./steps/echo";
import { hello } from "./steps/hello";
import { last } from "./steps/last";
import { logFailure } from "./steps/log-failure";
import { notifyLog } from "./steps/notify-log";
import { notifyWebhook } from "./steps/notify-webhook";
import { polled } from "./steps/polled";
import { sendSignals } from "./steps/send-signals";
import { smoke } from "./steps/smoke";

export default pipeline({
  name: "v2 test fixture",
  description: "End-to-end fixture: file refs between steps, a parallel stage, nested and multi-field when blocks, and a config select.",
  input: M.TestInput,
})
  .stage({ systemName: "hello" }, hello)
  .stage({ systemName: "count" }, count, echo)
  .stage({ systemName: "signals" }, sendSignals)
  .stage({ systemName: "receive" }, calledBack, polled)
  .when({ mode: "normal" }, p => p
    .stage({ systemName: "last" }, last)
    .when({ target: ["beta", "prod"] }, q => q
      .stage({ systemName: "beta" }, deployBeta)
      .when({ target: "prod" }, r => r
        .stage({ systemName: "prod" }, deployProd)
        .when({ smoke: true, mode: "normal" }, t => t.stage({ systemName: "smoke" }, smoke)))))
  .select(NOTIFY, {
    none: p => p,
    log: p => p.stage({ systemName: "notify" }, [notifyLog, from => ({ request: from.input })]),
    webhook: p => p.stage({ systemName: "notify" }, [notifyWebhook, from => ({ request: from.input })]),
  })
  .onFailure(logFailure);
