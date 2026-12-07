# Test matrix: acceptance gates, expected and actual results

Date of these results: 2026-12-07. Environment: Ubuntu 24.04 container, .NET SDK 10.0.404, Dovecot 2.3.21
as a real IMAP/POP3 server. **No test has been run on Windows, against Classic Outlook, against a real PST
file, through an interactive Microsoft sign-in or against Exchange Online.** Nothing below is live proof
of those. Production readiness must not be declared until the live steps at the end pass.

Evidence levels used in the tables:

| Level | Meaning |
|---|---|
| **Real protocol** | Production connector code against a real Dovecot server over TLS (`tests/MailBridge.IntegrationTests`) |
| **Synthetic** | Production engine and storage against in-memory test accounts with fault injection (`tests/MailBridge.Testing`). Simulated; not proof of provider behaviour |
| **Faked boundary** | Production connector logic with the external boundary replaced by a test double (Outlook helper process, PST reader) |
| **Not run** | Code exists; it could not be executed here |

## How to run

```bash
export PATH=/opt/dotnet:$PATH            # wherever the .NET 10 SDK is
dotnet test MailBridge.slnx              # everything; integration tests need dovecot-imapd and dovecot-pop3d installed
MAILBRIDGE_BENCH=50000 dotnet test tests/MailBridge.Tests --filter Large_inventory_benchmark --logger "console;verbosity=detailed"
```

Totals are recorded in the [README](../README.md#current-state).

## Section 14 gates

| Gate | Required result | Tests | Level | Actual |
|---|---|---|---|---|
| Existing POP3 Outlook profile, no 365 Outlook profile | Historical and live mail reaches the chosen 365 folder | `Opening_scenario_over_real_imap_…`, `Pop3_source_is_migrated_once_and_the_server_keeps_every_message`; Outlook connector tests | Real protocol for direct POP3/IMAP → IMAP destination; faked boundary for Outlook | Pass at those levels. **Outlook profile and Exchange Online: not run** (live step L1–L4) |
| Two sources, two tenants, multiple branches | Correct routing, isolated authentication, no cross-tenant leakage | `Two_tenants_and_fan_out_stay_isolated`, `Tokens_are_bound_to_the_configured_tenant_and_identity`, second mapping in the opening scenario | Synthetic; unit | Pass. Two real tenants: not run (L8) |
| Inbox to Customers, original retained versus removed | Correct copy versus move with verified final paths | `Opening_scenario_over_real_imap_copy_then_move_then_copy_…` | Real protocol (real `UID MOVE`, byte comparison) | Pass |
| A to B to C, events reversed, delayed or missing | Final location converges without stale operations | `Chain_of_moves_A_to_B_to_C_…`, `Chain_observed_step_by_step_and_back_again`, `Destination_folder_scanned_before_the_origin_is_not_mistaken_for_a_copy` | Synthetic | Pass |
| Outlook rule, bulk move, offline filing and restart | Reconciliation catches missing events | `Bulk_move_by_a_rule_while_the_application_is_closed_…`, `Bulk_change_above_the_threshold_waits_for_approval`, `Restart_between_scan_and_upload_…` | Synthetic; real protocol for restart | Pass. Real Outlook rule: not run (L5) |
| Identical messages, absent or reused Message-ID | Multiplicity preserved, uncertain matches held | `Identical_messages_are_each_migrated_…`, `Messages_without_message_id_…`, `Reused_message_id_with_different_content_…`, `Strong_provider_identity_follows_a_move_…` | Synthetic | Pass |
| Destination already contains matching mail | Existing item never moved, overwritten or deleted | `Pre_existing_identical_destination_mail_is_matched_not_duplicated_and_never_moved` | Synthetic | Pass |
| User moves destination independently | Explicit conflict, no automatic reversal | `User_moving_the_migrated_copy_in_the_destination_stops_mailbridge_touching_it` | Synthetic | Pass |
| Source folder permission loss or disconnected PST | No mass moves or deletions | `Source_unavailable_then_back_…`, `Incomplete_listing_is_never_treated_as_deletion_…`, Outlook `Store_and_folder_problems_are_provider_unavailable_…`, PST `Device_failure_while_listing_…`, `Exclusively_held_file_is_reported_as_locked` | Synthetic; faked boundary | Pass. Real disconnected PST: not run (L6) |
| Deleted Items, excluded subtree and source purges | Target retained by default | `Mirror_moves_never_deletes_…`, `Move_to_an_unmapped_folder_such_as_deleted_items_…`, `Excluded_subtree_is_not_migrated_…`, `Full_mirror_soft_deletes_only_after_grace_and_explicit_approval_…` | Synthetic | Pass |
| Crash before and after APPEND or MOVE acknowledgement | Reconcile before retry, no blind duplicates | `Connection_lost_around_append_…`, `Connection_lost_around_move_…`, `Process_killed_while_append_is_in_flight_…` (with and without UIDPLUS), `Restart_between_scan_and_upload_…` | Synthetic fault injection; real protocol for restart | Pass |
| UIDVALIDITY reset, lost database or mapping edit | Rebuild safely without fabricated ownership | `Uidvalidity_reset_at_the_destination_…`, `Lost_database_is_rebuilt_from_the_destination_…`, `Mapping_edit_retargets_future_work_…` | Synthetic | Pass |
| New mail during a large backfill | Prompt processing without starving historical work | `Live_mail_overtakes_a_large_backfill` | Synthetic | Pass |
| Shared mailbox, expired token, quota, IMAP blocked | Actionable status and unaffected jobs continue | `Destination_refusals_pause_work_without_data_loss_…` (auth, quota, throttle), `Destination_offline_or_imap_blocked_keeps_everything_queued`, `Wrong_password_is_reported_as_authentication_required_…` | Synthetic; real protocol for the password case | Pass. **Shared mailbox with a delegate token: not run** (L7) |
| HTML, Unicode, inline images, BCC, attached email, large file | Correct content and documented fidelity exceptions | `Fidelity_html_unicode_inline_image_bcc_attached_email_and_large_attachment_arrive_byte_identical`, `Destination_append_preserves_bytes_flags_and_internal_date_…` | Real protocol | Pass for IMAP/POP3 sources (byte-identical). Outlook and PST rebuild MIME from MAPI properties; exceptions are in [known-limitations.md](known-limitations.md); real conversion not run (L3, L6) |
| Outlook x86 and x64, lock, reboot and sleep | Correct session recovery and visible gaps | Outlook `Bitness_…`, `The_helper_matching_outlooks_bitness_is_chosen`, `A_crash_fails_everything_waiting_…`, `After_a_helper_restart_…`; engine heartbeat-gap handling in `Source_unavailable_then_back_…` | Faked boundary; synthetic | Pass at those levels. **Real x86/x64 Outlook, lock, sleep, reboot: not run** (L9) |
| Silent installation, upgrade, removal and stale heartbeat | Preserved state, reliable health reporting, clean shutdown | `Health_snapshot_is_written_without_identifying_content_and_goes_stale_and_stopped`, `Agent_migrates_in_the_background_and_the_command_line_controls_it`, `Invalid_arguments_and_absent_agent_give_the_documented_exit_codes` | Real agent process logic over a real pipe (on Linux) | Health and CLI: pass. **MSI not built; PowerShell scripts not parsed or run** (L10) |

## Additional required tests

| Topic | Tests | Level | Actual |
|---|---|---|---|
| Direct IMAP | `Imap_source_reads_without_marking_anything_as_read`, `Imap_source_raises_a_hint_when_new_mail_arrives`, opening scenario | Real protocol | Pass |
| POP3 with UIDL | `Pop3_source_lists_and_fetches_and_never_deletes` | Real protocol | Pass |
| POP3 without UIDL | fallback identification is implemented (`Pop3SourceConnector`) | **Not run**: Dovecot always offers UIDL | Untested |
| Standalone PST | `tests/MailBridge.Pst.Tests` (56) | Faked reader; two opt-in tests need a real file | Pass; real PST not run (L6) |
| Date boundaries | `Date_range_boundaries_are_inclusive_in_the_configured_time_zone` | Synthetic | Pass |
| Newly created subfolders | `New_subfolder_is_discovered_and_a_move_into_it_is_followed` | Synthetic | Pass |
| Rename collisions | `Source_folder_rename_never_moves_destination_mail_without_the_switch_and_an_approval`, `Source_folders_that_differ_only_by_case_…` | Synthetic | Pass |
| Conflicting fan-in | `Fan_in_from_two_sources_into_one_folder_keeps_both_and_follows_each_move` | Synthetic | Pass |
| Unsupported MOVE | `Server_without_move_blocks_the_move_and_does_not_fall_back_to_copy_and_delete` | Synthetic | Pass |
| Server without UIDPLUS | `Server_without_uidplus_is_handled_by_finding_the_appended_message` | Synthetic | Pass |
| Cross-mailbox moves | `Move_between_folders_that_map_to_different_mailboxes_copies_and_retains_the_first_copy` | Synthetic | Pass |
| Concurrent scans | `Concurrent_runs_over_the_same_scope_do_not_duplicate_work` | Synthetic | Pass |
| Corrupted items | `Malformed_item_does_not_stop_the_folder_…`, PST `Corrupt_item_is_a_permanent_item_failure_…` | Synthetic; faked boundary | Pass |
| Low disk | `Low_disk_space_holds_uploads_without_failing_them_and_resumes` | Synthetic | Pass |
| Throttling | `Destination_refusals_pause_work_…(Throttle)` | Synthetic | Pass |
| Bandwidth caps | `Bandwidth_cap_slows_uploads_but_loses_nothing` | Synthetic | Pass |
| Security redaction | `Log_scrubber_removes_credentials`, health snapshot test, `tests/MailBridge.Reporting.Tests` (redaction, formula injection) | Unit | Pass |
| Deep report accuracy | `Verification_and_cutover_readiness_reflect_the_true_state`, deep verify in the fidelity test, Reporting tests | Synthetic; real protocol | Pass |
| Untrusted TLS certificate | `Untrusted_certificate_is_refused_with_no_fallback` | Real protocol | Pass |
| Unsafe configuration refused | `Api_refuses_unsafe_configuration` | Agent API | Pass |

## Benchmark (engine overhead only)

Measured 2026-12-07 on a 4-core, 15 GiB Linux container, Debug build, in-memory synthetic accounts, real
SQLite file with `synchronous=FULL`. It measures MailBridge's bookkeeping; it says nothing about Outlook,
network or Exchange Online throttling, which will dominate in practice.

| Measure | 5,000 items / 51 folders | 50,000 items / 51 folders |
|---|---|---|
| Initial scan, plan and upload | 16.5 s (304 items/s) | 178.5 s (280 items/s) |
| Full pass with no changes | 0.1 s | 0.3 s |
| Moves detected and applied (10 % of items) | 2.3 s (216/s) | 22.6 s (221/s), after the bulk-change approval |
| Standard verification | 1.1 s | 11.1 s |
| Peak working set (includes the synthetic mailboxes held in memory) | 243 MiB | 327 MiB |
| Database size | 9.2 MiB (≈1.9 kB/item) | 86.7 MiB (≈1.8 kB/item) |

UI responsiveness has **not** been measured, and the WPF application has never been rendered: WPF cannot run in this environment (L11). `tests/MailBridge.App.Tests` (41) covers the view models against a real in-process agent and static checks of the XAML only.

## Smallest remaining live validation

Prerequisites: a Windows 11 x64 test PC with Classic Outlook, a designated **test** Microsoft 365 tenant and
test mailboxes, a throwaway POP3/IMAP source account, the Entra registration from
[entra-setup.md](entra-setup.md). Never use customer data for these.

| Step | What to do | Pass when |
|---|---|---|
| L0 | `.\scripts\build.ps1 -AcceptWixEula` on Windows | Tests pass on Windows; `artifacts\installer\*.msi` is produced |
| L1 | `.\deploy\Install-MailBridge.ps1 -InstallerPath <msi> -EntraClientId <guid>`; sign in to Windows as the test user; `MailBridge.exe --status --json` | Exit 0 or 4; the agent is running; the tray icon is present |
| L2 | **Microsoft 365 Accounts → Add → Sign in** on a PC whose Outlook has no profile for that mailbox | Sign-in succeeds; **Test** lists the mailbox folders. Confirms the scope, redirect URIs and IMAP XOAUTH2 |
| L3 | **Source Accounts → Discover**; map the POP3 account's Inbox to a 365 folder; start | History appears in the 365 folder; open several messages in Outlook on the web and compare with the originals (HTML, attachments, dates, read state) |
| L4 | Send a new message to the POP3 account | It appears in the 365 folder within the monitoring interval |
| L5 | In Outlook: copy a message to a mapped folder, then move another; then create a rule that moves ten messages; close MailBridge, move five more, reopen | One extra copy for the copy; one moved copy for each move; no duplicates; `MailBridge.exe --verify` exits 0 |
| L6 | Add a standalone PST as a source, map a folder, run; then rename the PST file while running | Mail arrives; after the rename the source shows unavailable and nothing is moved or deleted in 365 |
| L7 | Add a shared mailbox, signing in as a delegate with Full Access | Folders list; an upload succeeds |
| L8 | Add a mailbox from a second test tenant and a second replication set | Each set uploads only to its own tenant |
| L9 | Repeat L3 with 32-bit Outlook; lock the PC, sleep it for 15 minutes, restart Outlook, reboot | Migration resumes each time; the gap is listed in Live Activity; no duplicates |
| L10 | Kill `MailBridge.Agent.exe` during a large upload and restart; run `Upgrade-MailBridge.ps1` with a higher version; run `Get-MailBridgeHealth.ps1` as SYSTEM; `Uninstall-MailBridge.ps1` | No duplicates after the kill; state survives the upgrade; health reports stale after 10 minutes without the agent; uninstall leaves 365 content and the user's data folder as documented |
| L11 | Open every page in light and dark themes at 1366×768 and at 150 % scaling; use keyboard only; use the tray menu; drag folders in Folder Mappings; scroll and filter the Migration Queue during a 50,000-item backfill | Every page renders and works; the window stays responsive |
| L12 | Certificate sign-in (optional) | Confirms which `.default` scope the IMAP endpoint accepts (see entra-setup.md §6) |
