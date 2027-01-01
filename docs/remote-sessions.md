# Remote sessions: what happens when the connection, the page or the server goes away

A job runs in the server. The page (on this computer, on a phone, on both) only shows it and sends commands, so closing it
never cancels anything. Each row was tried before and after the changes of issue 111; "Checked by" says how.

| Scenario | Before | Now | Checked by |
|---|---|---|---|
| Close the tab and open the session on another device | The job went on and every stored event arrived once, but an answer being written showed only what came after the page opened | The same, and the answer shows from its first word | `JobAcceptTests.Closing_the_page_leaves_the_job_running...`, `TaskEventHubTests` |
| The connection drops and comes back | The pieces of the answer written meanwhile were missing until the job ended | The page connects again and gets the whole text; no event is missing or repeated | `stream.test.ts`; a 12 s cut in the browser, with a numbered answer |
| The network changes (Wi-Fi to mobile) and the old connection dies without an error | The page stayed on it: stored events and the answer stopped, while the status went on by polling | It connects again when the browser says the network is back, when the page returns after 15 s hidden, or 5 s after the state shows an event that did not arrive | `stream.test.ts` (simulated) |
| The server does not answer | Only a mark in the sidebar, which a phone hides | A notice above the session says so, and that what was asked for keeps running | Browser, 390 px wide |
| The server restarts in the middle of a job | The job ends as `interrupted` and is resumed in the same job, by a person or by itself with `Capataz:AutoResumeInterrupted`; an open page did not follow it again | The same, and the page follows it again | `JobFlowTests.Interrupted_job_is_resumed...`, `stream.test.ts` |
| The process of a worker dies | The subtask goes to the next worker, which continues from the partial commit | The same | `FailoverContinuationTests`, `AcpProcessPoolTests` |
| The machine restarts | For the server, the same as a crash: the jobs are closed as `interrupted` at the next start | The same | `JobFlowTests`, `JobBaseSyncerTests.Initializer_tracks_interrupted...`; no machine was restarted |
| The same message is sent twice because the answer was lost | Two jobs | One: the page asks again with the same `idempotencyKey` | `JobAcceptTests.A_message_the_page_sends_again...`, `store.send.test.ts`; a lost answer in the browser |
| Two devices resume the same job at once | Both went in; the second ended in a `500` and could delete branches of the job that was starting | One resumes; the other gets `409` | `ResumeWideTests.A_cancelled_job_resumes...` |
| Two devices merge at once | One merge, recorded twice, so the `postMerge` hook could run twice | One merge, one record | `FolderDeliveryTests` |
| One merges, or runs the plan, while the other discards or resumes | They could run together | One at a time for each job: the second sees what the first did | The same lock as the two rows above; this pair has no test of its own |
| Two devices answer the same approval | The first counts, the second gets `409` | The same | `McpApprovalTests` |
| Two devices send different messages to the same session at once | Two jobs that continue the same one | The same: neither message is dropped | Read in the code |

Not tried: a real phone on a real mobile network, and a real restart of the machine.

Requests from other sites, tokens and limits are in [api.md](api.md). The token does not go in the address: the browser
exchanges it for a session cookie.
