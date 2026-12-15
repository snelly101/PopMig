# Test matrix: acceptance gates, expected and actual results

Date of these results: 2026-12-10. Two environments were used:

- **Linux**: Ubuntu 24.04 container, .NET SDK 10.0.404, Dovecot 2.3.21 as a real IMAP/POP3 server.
- **Windows**: a GitHub-hosted Windows Server 2025 machine (10.0.26100), Windows PowerShell 5.1, interactive
  desktop session, driven by [.github/workflows/windows-validation.yml](../.github/workflows/windows-validation.yml).

**No test has been run against Classic Outlook, a real PST file, an interactive Microsoft sign-in or Exchange
Online.** The MSI has been built and installed, upgraded and removed on the Windows build machine only. Nothing below is live proof of those. Production readiness must not be
declared until the live steps at the end pass.

Evidence levels used in the tables:

| Level | Meaning |
|---|---|
| **Real protocol** | Production connector code against a real Dovecot server over TLS (`tests/MailBridge.IntegrationTests`), Linux |
| **Real Windows** | Production code executed on the Windows machine: tests of Windows-only behaviour, the rendered desktop application, the published executables, the deployment scripts under Windows PowerShell 5.1 |
| **Synthetic** | Production engine and storage against in-memory test accounts with fault injection (`tests/MailBridge.Testing`). Simulated; not proof of provider behaviour |
| **Faked boundary** | Production connector logic with the external boundary replaced by a test double (Outlook helper process, PST reader) |
| **Not run** | Code exists; it could not be executed in either environment |

## How to run

```bash
export PATH=/opt/dotnet:$PATH            # wherever the .NET 10 SDK is
dotnet test MailBridge.slnx              # Linux: everything except the rendering test; needs dovecot-imapd and dovecot-pop3d
MAILBRIDGE_BENCH=50000 dotnet test tests/MailBridge.Tests --filter Large_inventory_benchmark --logger "console;verbosity=detailed"
pwsh -NoProfile -File deploy/tests/Test-DeployLogic.ps1
```

On Windows the workflow runs `scripts\ci\Test-Scripts.ps1`, `deploy\tests\Test-DeployLogic.ps1`,
`scripts\build.ps1 -SkipTests -SkipInstaller`, `scripts\ci\Invoke-Tests.ps1` and
`scripts\ci\Smoke-PublishedApp.ps1`; with the WiX licence terms accepted by the repository owner it also builds
two MSI packages and runs `scripts\ci\Smoke-Installer.ps1`. Totals are in
[TASKS.md](../TASKS.md#test-totals).

## Section 14 gates

| Gate | Required result | Tests | Level | Actual |
|---|---|---|---|---|
| Existing POP3 Outlook profile, no 365 Outlook profile | Historical and live mail reaches the chosen 365 folder | `Opening_scenario_over_real_imap_…`, `Pop3_source_is_migrated_once_and_the_server_keeps_every_message`, `Pop3_server_without_uidl_…`; Outlook connector tests | Real protocol for direct POP3/IMAP into an IMAP destination; faked boundary for Outlook | Pass at those levels. **Outlook profile and Exchange Online: not run** (L2–L5) |
| Two sources, two tenants, multiple branches | Correct routing, isolated authentication, no cross-tenant leakage | `Two_tenants_and_fan_out_stay_isolated`, `Tokens_are_bound_to_the_configured_tenant_and_identity`, `The_tenant_check_is_never_skipped`, `Destination_writes_are_capped_per_tenant_…`, destination host allow-list tests | Synthetic; unit | Pass. Two real tenants: not run (L8) |
| Inbox to Customers, original retained versus removed | Correct copy versus move with verified final paths | `Opening_scenario_over_real_imap_copy_then_move_then_copy_…` | Real protocol (real `UID MOVE`, byte comparison) | Pass |
| A to B to C, events reversed, delayed or missing | Final location converges without stale operations | `Chain_of_moves_A_to_B_to_C_…`, `Chain_observed_step_by_step_and_back_again`, `Message_moved_twice_before_its_upload_…`, `Message_filed_while_its_upload_is_in_flight_…`, `Second_source_move_while_the_first_destination_move_is_uncertain_still_converges` | Synthetic | Pass |
| Outlook rule, bulk move, offline filing and restart | Reconciliation catches missing events | `Bulk_move_by_a_rule_while_the_application_is_closed_…`, `Mass_move_seen_over_several_passes_still_waits_for_approval`, `Restart_between_scan_and_upload_…`, `Crash_between_recognising_a_move_and_queueing_it_still_moves_the_copy` | Synthetic; real protocol for restart | Pass. Real Outlook rule: not run (L5) |
| Identical messages, absent or reused Message-ID | Multiplicity preserved, uncertain matches held | `Identical_messages_are_each_migrated_…`, `Messages_without_message_id_…`, `Reused_message_id_with_different_content_…`, `One_of_two_identical_messages_reappearing_elsewhere_is_held_as_ambiguous_…`, `Default_policy_never_skips_a_message_without_message_id_on_headers_alone`, `Possible_match_held_for_review_…` | Synthetic | Pass |
| Destination already contains matching mail | Existing item never moved, overwritten or deleted | `Pre_existing_identical_destination_mail_is_matched_not_duplicated_and_never_moved`, `Mail_delivered_independently_after_a_failed_upload_is_never_claimed_as_owned_or_moved` | Synthetic | Pass |
| User moves destination independently | Explicit conflict, no automatic reversal | `User_moving_the_migrated_copy_in_the_destination_stops_mailbridge_touching_it`, `Copy_that_really_is_gone_is_still_reported_…` | Synthetic | Pass |
| Source folder permission loss or disconnected PST | No mass moves or deletions | `Folder_hidden_by_permission_loss_causes_no_moves_or_deletions_is_reported_and_recovers_without_duplicates`, `Mail_in_a_folder_that_can_no_longer_be_seen_is_never_proposed_for_deletion`, `Message_moved_to_another_account_of_the_set_that_cannot_be_read_…`, `Folder_that_cannot_be_listed_backs_off_by_itself_…`, PST `Device_failure_while_listing_…` | Synthetic; faked boundary | Pass. Real disconnected PST: not run (L6) |
| Deleted Items, excluded subtree and source purges | Target retained by default | `Mirror_moves_never_deletes_…`, `Move_to_an_unmapped_folder_such_as_deleted_items_…`, `Excluded_subtree_is_not_migrated_…`, `Message_moved_to_a_folder_outside_the_selection_is_not_proposed_for_deletion_…`, `Mail_no_longer_offered_by_a_pop3_server_is_never_proposed_for_deletion`, `Full_mirror_soft_deletes_only_after_grace_and_explicit_approval_…` | Synthetic | Pass |
| Crash before and after APPEND or MOVE acknowledgement | Reconcile before retry, no blind duplicates | `Connection_lost_around_append_…`, `Connection_lost_around_move_…`, `Process_killed_while_append_is_in_flight_…`, `Process_killed_around_a_move_…`, `Process_killed_after_the_upload_was_journalled_but_before_it_was_sent_…`, `Uncertain_upload_stays_uncertain_while_the_mailbox_cannot_be_inspected_…` | Synthetic fault injection; real protocol for restart | Pass |
| UIDVALIDITY reset, lost database or mapping edit | Rebuild safely without fabricated ownership | `Uidvalidity_reset_at_the_destination_…`, `Move_after_a_destination_identifier_reset_that_shifted_uids_moves_nothing`, `Source_folder_rebuilt_between_listing_and_upload_never_uploads_the_wrong_message` (real protocol), `Lost_database_is_rebuilt_from_the_destination_…`, `Mapping_edit_retargets_future_work_…`, schema upgrade tests | Synthetic; real protocol | Pass |
| New mail during a large backfill | Prompt processing without starving historical work | `Live_mail_overtakes_a_large_backfill`, `Continuous_live_mail_does_not_starve_the_backfill`, `Long_first_inventory_is_recorded_page_by_page_and_gives_way_to_new_mail`, `Upload_queue_is_bounded_per_set_…` | Synthetic | Pass |
| Shared mailbox, expired token, quota, IMAP blocked | Actionable status and unaffected jobs continue | `Destination_refusals_pause_work_without_data_loss_…`, `Mailbox_that_cannot_be_written_to_does_not_hold_up_history_for_another_mailbox_…`, `Messages_the_destination_cannot_take_do_not_stop_the_mailbox`, `Wrong_password_is_reported_as_authentication_required_…` | Synthetic; real protocol for the password case | Pass. **Shared mailbox with a delegate token: not run** (L7) |
| HTML, Unicode, inline images, BCC, attached email, large file | Correct content and documented fidelity exceptions | `Fidelity_html_unicode_inline_image_bcc_attached_email_and_large_attachment_arrive_byte_identical`, `Destination_append_preserves_bytes_flags_and_internal_date_…`, MIME builder tests including signed and encrypted items, `Message_with_a_winmail_dat_part_…` | Real protocol; unit | Pass for IMAP/POP3 sources (byte-identical). Outlook and PST rebuild MIME; exceptions in [known-limitations.md](known-limitations.md); real conversion not run (L3, L6) |
| Outlook x86 and x64, lock, reboot and sleep | Correct session recovery and visible gaps | Outlook `Bitness_…`, `A_crash_fails_everything_waiting_…`, `Published_helper_starts_and_answers_and_reports_outlook_honestly` (x64 and x86), `Sleep_gap_without_a_restart_is_recorded_blocks_cutover_and_is_cleared_…` | Faked boundary; real Windows for the helper executables without Outlook; synthetic | Pass at those levels. **Real x86/x64 Outlook, lock, sleep, reboot: not run** (L9) |
| Silent installation, upgrade, removal and stale heartbeat | Preserved state, reliable health reporting, clean shutdown | `scripts/ci/Smoke-Installer.ps1` (MSI built with WiX 7, then `Install-`, `Detect-`, `Upgrade-`, `Uninstall-MailBridge.ps1` and `Get-MailBridgeHealth.ps1` against the installed product), `deploy/tests/Test-DeployLogic.ps1` (35 under Windows PowerShell 5.1), `scripts/ci/Smoke-PublishedApp.ps1`, shutdown and time-limit tests in `tests/MailBridge.Host.Tests` | Real Windows | Pass on the build machine: install with hash check and client id, detection, start-at-sign-in entry, health folder, repeat install does nothing, installed application starts its agent, health script reports OK, upgrade 0.0.9 → 0.1.0 while running keeps the state and leaves one registered product, uninstall keeps user data, data removal refused without the confirmation text and done with it. **Not run on a real PC or as SYSTEM from an RMM** (L1, L10) |

## Additional required tests

| Topic | Tests | Level | Actual |
|---|---|---|---|
| Direct IMAP | `Imap_source_reads_without_marking_anything_as_read`, `Two_downloads_overlap_with_two_fetch_connections_…`, `Idle_stops_presenting_rejected_credentials_…` | Real protocol | Pass |
| POP3 with UIDL | `Pop3_source_lists_and_fetches_and_never_deletes`, `One_sign_in_serves_a_listing_and_everything_that_follows_it_…` | Real protocol | Pass |
| POP3 without UIDL | `Pop3_source_without_uidl_identifies_messages_conservatively_and_says_so`, `Pop3_server_without_uidl_is_migrated_once_…` | Real protocol through a relay that hides UIDL | Pass |
| Standalone PST | `tests/MailBridge.Pst.Tests` (68) | Faked reader; two opt-in tests need a real file | Pass; real PST not run (L6) |
| Date boundaries | `Date_range_boundaries_are_inclusive_in_the_configured_time_zone` | Synthetic | Pass |
| Newly created subfolders | `New_subfolder_is_discovered_…`, `With_discovery_off_existing_subfolders_are_migrated_and_one_created_later_is_not` | Synthetic | Pass |
| Rename collisions | `Source_folder_rename_never_moves_destination_mail_without_the_switch_and_an_approval`, `Source_folders_that_differ_only_by_case_…` | Synthetic | Pass |
| Conflicting fan-in | `Fan_in_from_two_sources_into_one_folder_…`, `Same_source_folder_into_the_same_target_folder_through_two_sets_is_a_blocking_error` | Synthetic | Pass |
| Unsupported MOVE | `Server_without_move_blocks_the_move_…`, `Write_test_on_a_server_without_uidplus_and_move_says_so_and_never_copies_and_deletes` | Synthetic; real protocol | Pass |
| Cross-mailbox moves | `Move_between_folders_that_map_to_different_mailboxes_copies_and_retains_the_first_copy` | Synthetic | Pass |
| Concurrent scans | `Two_scans_of_one_folder_never_overlap_…`, `Correlation_keeps_running_while_other_threads_invalidate_and_read_the_mapping` | Synthetic | Pass |
| Corrupted items | `Malformed_item_does_not_stop_the_folder_…`, PST `Corrupt_item_is_a_permanent_item_failure_…` | Synthetic; faked boundary | Pass |
| Low disk, throttling, bandwidth caps | `Low_disk_space_holds_uploads_…`, `Destination_refusals_…(Throttle)`, `A_throttled_imap_command_becomes_a_throttled_error_…`, `Bandwidth_cap_slows_uploads_but_loses_nothing` | Synthetic; real protocol | Pass |
| Safety stop and pause | `Global_pause_stops_all_work_and_the_safety_stop_halts_every_write_to_microsoft_365`, `Stop_or_pause_engaged_after_the_destination_was_read_still_prevents_the_write` | Synthetic | Pass |
| Security redaction, secrets | `Log_scrubber_removes_credentials`, health snapshot test, reporting tests, `Dpapi_secret_store_round_trips_and_never_writes_plain_text`, `Control_pipe_allows_only_the_current_user_and_denies_network_clients` | Unit; real Windows for the last two | Pass |
| Deep report accuracy | `Verification_and_cutover_readiness_reflect_the_true_state`, `Copy_left_in_a_folder_other_than_the_mapped_one_makes_verification_unclean_…`, `Copy_uploaded_while_a_verification_runs_…` | Synthetic; real protocol | Pass |
| Destination write test | `Write_test_exercises_every_write_in_its_own_folder_…` | Real protocol | Pass; Exchange Online not run (L2) |
| Desktop application | `tests/MailBridge.App.Tests`; `tests/MailBridge.App.UiTests` | View models against a real agent; real Windows rendering | See "Desktop application on Windows" below |

## Desktop application on Windows

`tests/MailBridge.App.UiTests` opens the real main window against a real in-process agent, walks the first-launch
guide and every page in the light and dark themes at 1366×768 and at the minimum size 1024×640, and fails on any
exception, any data-binding error and any visible element laid out beyond the window. It writes a picture of
every state. On commit `be0b7e9` it rendered 76 states and passed. Passing this test shows that the screens load and fit; it does not show that
they are pleasant to use, and it does not cover keyboard use, drag and drop, display scaling or the sign-in window.

`scripts/ci/Smoke-PublishedApp.ps1` starts the published `MailBridge.UI.exe`, which starts the agent; drives the
sidebar through UI Automation; checks single-instance behaviour, the command line (status, pause, resume, delta,
verify, report export, health check), the health snapshot and `Get-MailBridgeHealth.ps1`, and that
`MailBridge.exe --shutdown` stops the whole application and it stays stopped. Passing.

## Benchmark (engine overhead only)

Measured 2026-12-10 on a 4-core, 15 GiB Linux container, Debug build, in-memory synthetic accounts, real SQLite
file with `synchronous=FULL`, 50,000 items in 51 folders. It measures MailBridge's bookkeeping; it says nothing
about Outlook, network or Exchange Online throttling, which will dominate in practice.

| Measure | Result |
|---|---|
| Initial scan, plan and upload | 646–658 items/s (two runs) |
| Full pass with no changes | 0.2–0.3 s |
| 5,000 moves detected and applied (after the bulk-change approval) | 300–320 moves/s |
| Standard verification | 5.6 s |
| Database size | about 93 MiB (1.9 kB per item) |

On the Windows machine an earlier build needed about three minutes for a 5,000-item pass, because every durable
commit waits for the disk; the engine has since been changed to commit once per acknowledged upload, and the
figure has not been measured again on Windows.

## Smallest remaining live validation

Prerequisites: a Windows 11 x64 test PC with Classic Outlook, a designated **test** Microsoft 365 tenant and test
mailboxes, a throwaway POP3/IMAP source account, the Entra registration from [entra-setup.md](entra-setup.md).
Never use customer data for these.

| Step | What to do | Pass when |
|---|---|---|
| L0 | Download `MailBridge-msi-build<number>` from the latest green *Windows validation* run on GitHub (or run `.\scripts\build.ps1 -AcceptWixEula` on a Windows PC) | You have the MSI that the run installed, upgraded to and removed on its build machine |
| L1 | `.\deploy\Install-MailBridge.ps1 -InstallerPath <msi> -EntraClientId <guid>`; sign in to Windows as the test user; `MailBridge.exe --status --json` | Exit 0 or 4; the agent is running; the tray icon is present |
| L2 | **Microsoft 365 Accounts → Add → Sign in** on a PC whose Outlook has no profile for that mailbox; then **Write test** | Sign-in succeeds; **Test** lists the folders; the write test reports what Exchange Online supports (append identity, server-side move, flags, dates) |
| L3 | **Source Accounts → Discover**; map the POP3 account's Inbox to a 365 folder; start | History appears in the 365 folder; open several messages in Outlook on the web and compare with the originals (HTML, attachments, dates, read state) |
| L4 | Send a new message to the POP3 account | It appears in the 365 folder within the monitoring interval |
| L5 | In Outlook: copy a message to a mapped folder, then move another; then create a rule that moves ten messages; close MailBridge, move five more, reopen | One extra copy for the copy; one moved copy for each move; no duplicates; `MailBridge.exe --verify` exits 0 |
| L6 | Add a standalone PST as a source (include a signed message), map a folder, run; then rename the PST file while running | Mail arrives and the signed message verifies in Outlook; after the rename the source shows unavailable and nothing is moved or deleted in 365 |
| L7 | Add a shared mailbox, signing in as a delegate with Full Access | Folders list; an upload succeeds |
| L8 | Add a mailbox from a second test tenant and a second replication set | Each set uploads only to its own tenant |
| L9 | Repeat L3 with 32-bit Outlook; lock the PC, sleep it for 15 minutes, restart Outlook, reboot | Migration resumes each time; the gap is listed and then cleared; no duplicates |
| L10 | Kill `MailBridge.Agent.exe` during a large upload and restart; cut the network during uploads; run `Upgrade-MailBridge.ps1` with a higher version; run `Get-MailBridgeHealth.ps1` as SYSTEM; `Uninstall-MailBridge.ps1` | No duplicates; note how often an interrupted upload ends as "not provably ours" (see known limitations); state survives the upgrade; health reports stale after 10 minutes without the agent; uninstall leaves 365 content and the user's data folder as documented |
| L11 | Use the desktop application by hand: keyboard only, drag folders in Folder Mappings, 150 % scaling, a 50,000-item queue | Everything reachable and readable; the window stays responsive |
| L12 | Certificate sign-in (optional); a Microsoft-hosted IMAP source with Microsoft sign-in | Confirms the scopes the endpoints accept (see entra-setup.md) |
