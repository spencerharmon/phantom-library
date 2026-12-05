# TTFB Reduction 034

Diagnosed 2026-12-05 UTC; read day033 first. **Diagnose-and-enqueue only**:
no runtime, measurement semantics, deployment or threshold change. Analytical
documentation justifies check=none; no latency improvement is claimed.

## New retained attempts

The read-only PVC snapshot retains 32 manifests, **14 newer than1795609113**:
nine completed measurements and five failed discoveries. This is retention,
not proof of one manifest per scheduled Job. The Oct30 manifest has aged out;
its committed day033 snapshot is used with a fresh historical metrics query.
All other comparison manifests remain in this snapshot. Discovery is contained
inside measure, not an additive wrapper stage.

| UTC / run_start | attempt_id | checkout | discovery s/exit | measure s/exit | push s/exit | guard s/exit |
| --- | --- | --- | --- | --- | --- | --- |
| Nov 26 05:47:55 / 1795672075 | 18cdecae115d49d8ae134dccfc625ed3 | 40a2fa0 | 61/1 | 61/1 | absent | absent |
| Nov 26 05:49:18 / 1795672158 | f7a30cc2c91b403a81694f5facdb1575 | 40a2fa0 | 4/0 | 627/0 | 0/0 | 6/3 |
| Nov 26 12:17:32 / 1795695452 | 27451b215fc647e5801230dc54fb68c1 | 038fbc4 | 30/0 | 545/0 | 0/0 | 10/3 |
| Nov 29 00:57:46 / 1795913866 | a0e4a15fcb654d4291f5785fbf9b2f32 | 50128f1 | 61/1 | 62/1 | absent | absent |
| Nov 29 00:59:49 / 1795913989 | 7e1bd359bbc04d9a864f7d57ad694335 | 50128f1 | 74/1 | 74/1 | absent | absent |
| Nov 29 12:17:05 / 1795954625 | a2ebd145c649484ca157eb4a5ee424a5 | 50128f1 | 23/1 | 23/1 | absent | absent |
| Nov 29 12:17:44 / 1795954664 | 6beda87153814038bb71d1832736ba29 | 50128f1 | 13/0 | 684/0 | 0/0 | 5/3 |
| Nov 30 12:17:05 / 1796041025 | 60b5b7f47bec4f58b04985481d443f9a | 50128f1 | 71/1 | 71/1 | absent | absent |
| Nov 30 12:18:46 / 1796041126 | a81a16247b7141329b5c7775242977fe | 50128f1 | 13/0 | 704/0 | 0/0 | 5/3 |
| Dec 01 12:17:05 / 1796127425 | 9ca431b202534079898100cfecb77db6 | 50128f1 | 22/0 | 734/0 | 0/0 | 4/3 |
| Dec 02 12:17:04 / 1796213824 | a1ac6c58c6014255ae081fb1ae79b353 | 50128f1 | 21/0 | 698/0 | 0/0 | 5/3 |
| Dec 03 12:17:04 / 1796300224 | d245960951ac44e788406cfc6a63f6c8 | 50128f1 | 21/0 | 673/0 | 0/0 | 5/3 |
| Dec 04 12:17:04 / 1796386624 | e3edee28ebce4b2081058fd8a374f7e5 | 50128f1 | 20/0 | 667/0 | 0/0 | 4/3 |
| Dec 05 12:17:04 / 1796473024 | 318a13a4a61748bd85ac3bd87b153796 | 50128f1 | 23/0 | 652/0 | 0/0 | 4/3 |

The five excluded discoveries are:1795672075 movie-request-failed (curl28,
HTTP000);1795913866 user-request-failed (28/000);1795913989 series-request-failed
(28/000);1795954625 episode-request-failed (22/500);1796041025
series-request-failed (28/000). None has browse samples, flow push or guard;
none belongs in a 36-sample denominator. The previously excluded
1795609024 series timeout remains excluded too. Short failures are not fast
successful measurements. No server root cause is inferred from these reasons.

## Push bindings (before duration comparison)

Every historical query below was rerun. Each flow push VALUE falls in the
manifest's push-stage second; each daily push follows the recorded guard
completion. Latest guard starts1796473677, lasts4s, daily push1796473681.8513963.
These are temporal bindings, not attempt-ID receipts; concurrent-writer
ambiguity is not mathematically excluded (live CronJob concurrency is Forbid).

| evaluation | run_start | flow push value | daily push value |
| --- | --- | --- | --- |
| 1793361200 | 1793359027 | 1793361169.4467623 | 1793361174.3147707 |
| 1794113444.263 | 1794053824 | 1794054641.644034 | 1794054646.763412 |
| 1794141100 | 1794140228 | 1794140993.9278193 | 1794140998.84607 |
| 1794573200 | 1794572228 | 1794573078.935169 | 1794573085.3758104 |
| 1794725505.021 | 1794658629 | 1794659236.9590526 | 1794659241.4343555 |
| 1794745789 | 1794745030 | 1794745694.992348 | 1794745699.763486 |
| 1794832161 | 1794831428 | 1794832062.5569715 | 1794832071.4278424 |
| 1795045978 | 1795045297 | 1795045883.7842288 | 1795045888.1096196 |
| 1795609819 | 1795609113 | 1795609725.6506348 | 1795609730.0128436 |
| 1795672881 | 1795672158 | 1795672785.6027906 | 1795672791.9356966 |
| 1795696102 | 1795695452 | 1795696002.7423148 | 1795696012.7634776 |
| 1795955444 | 1795954664 | 1795955349.573105 | 1795955354.077602 |
| 1796041925 | 1796041126 | 1796041830.6525342 | 1796041835.907623 |
| 1796128253 | 1796127425 | 1796128159.3914382 | 1796128164.035704 |
| 1796214617 | 1796213824 | 1796214522.2004313 | 1796214527.268869 |
| 1796300993 | 1796300224 | 1796300898.458335 | 1796300903.117023 |
| 1796387386 | 1796386624 | 1796387292.402927 | 1796387296.8989391 |
| 1796473771 | 1796473024 | 1796473677.0446308 | 1796473681.8513963 |

The current instant query is **not empty this time**:107 series with identical
labels/values to the latest historical batch, daily run_start1796473024 and
flow push1796473677.0446308. Its evaluation timestamp does not create a new
run; the push is from12:27:57 UTC, before this15:40+ diagnosis. An empty
query, such as day033's, would likewise not mean zero errors.

## Durations AND errors

Cells are **median seconds, errors/runs** for all three samples, including
failed/zero-duration skipped samples. These are full HTTP-flow timings, not
raw server TTFB, successful-only medians or browser paint. Episode browse
means **Shows root**, not timed series/season/episode navigation. Oct30/Nov7/Nov8
used the older edge path; newer Service measurements exclude TLS/ingress/OIDC.
Cross-path comparisons are descriptive, not a controlled speedup estimate.

### Five old baselines

| flow / type | Oct 30 11:17:07 / 1793359027 | Nov 07 12:17:04 / 1794053824 | Nov 08 12:17:08 / 1794140228 | Nov 13 12:17:08 / 1794572228 | Nov 14 12:17:09 / 1794658629 |
| --- | --- | --- | --- | --- | --- |
| list_load / movie | 10.118952, 3/3 | 92.149758, 0/3 | 91.135839, 0/3 | 103.210877, 0/3 | 75.935962, 0/3 |
| sort_change / movie | 30.393210, 3/3 | 85.425209, 0/3 | 90.006179, 0/3 | 111.128244, 1/3 | 74.556553, 0/3 |
| info_open / movie | 0.041445, 0/3 | 0.053861, 0/3 | 0.058460, 0/3 | 0.033739, 0/3 | 0.030881, 0/3 |
| get_sources / movie | 0.029544, 0/3 | 0.042807, 0/3 | 0.039677, 0/3 | 0.025077, 0/3 | 0.015017, 0/3 |
| materialise / movie | 0.031143, 0/3 | 0.039514, 0/3 | 0.037035, 0/3 | 0.022006, 0/3 | 0.013739, 0/3 |
| play_materialised / movie | 0.031667, 0/3 | 0.043975, 0/3 | 0.058742, 0/3 | 0.028043, 0/3 | 0.013604, 0/3 |
| list_load / episode | 343.661371, 2/3 | 26.283003, 0/3 | 27.062847, 0/3 | 30.365053, 0/3 | 22.302643, 0/3 |
| sort_change / episode | 36.425254, 3/3 | 24.448986, 0/3 | 26.264750, 0/3 | 32.689070, 0/3 | 21.934159, 0/3 |
| info_open / episode | 0.048825, 3/3 | 0.037072, 0/3 | 0.044795, 0/3 | 0.048761, 0/3 | 0.020936, 0/3 |
| get_sources / episode | 0.030021, 3/3 | 0.027547, 0/3 | 0.035536, 0/3 | 0.023320, 0/3 | 0.013652, 0/3 |
| materialise / episode | 0.029920, 3/3 | 30.085435, 3/3 | 0.053166, 0/3 | 0.031458, 0/3 | 0.012804, 0/3 |
| play_materialised / episode | 0.032538, 3/3 | 0.028753, 3/3 | 0.033450, 0/3 | 0.029975, 0/3 | 0.012791, 0/3 |
| total errors/runs | 23/36 | 6/36 | 0/36 | 1/36 | 0/36 |

### Four day033 batches

| flow / type | Nov 15 12:17:10 / 1794745030 | Nov 16 12:17:08 / 1794831428 | Nov 18 23:41:37 / 1795045297 | Nov 25 12:18:33 / 1795609113 |
| --- | --- | --- | --- | --- |
| list_load / movie | 79.698064, 0/3 | 76.019322, 0/3 | 72.441434, 0/3 | 76.096095, 0/3 |
| sort_change / movie | 75.344849, 0/3 | 77.692698, 0/3 | 69.639986, 0/3 | 76.084308, 0/3 |
| info_open / movie | 0.022502, 0/3 | 0.029551, 0/3 | 0.024034, 0/3 | 0.021984, 0/3 |
| get_sources / movie | 0.011608, 0/3 | 0.013196, 0/3 | 0.014122, 0/3 | 0.012349, 0/3 |
| materialise / movie | 0.020270, 0/3 | 0.013546, 0/3 | 0.012254, 0/3 | 0.012430, 0/3 |
| play_materialised / movie | 0.015085, 0/3 | 0.017209, 0/3 | 0.013601, 0/3 | 0.012480, 0/3 |
| list_load / episode | 23.809120, 0/3 | 20.758448, 0/3 | 20.475425, 0/3 | 20.414236, 0/3 |
| sort_change / episode | 22.676193, 0/3 | 22.377047, 0/3 | 20.742639, 0/3 | 20.732964, 0/3 |
| info_open / episode | 0.023106, 0/3 | 0.020585, 0/3 | 0.019019, 0/3 | 0.020146, 0/3 |
| get_sources / episode | 0.012878, 0/3 | 0.010484, 0/3 | 0.009592, 0/3 | 0.009628, 0/3 |
| materialise / episode | 0.013418, 0/3 | 0.034004, 3/3 | 0.030082, 3/3 | 0.030396, 3/3 |
| play_materialised / episode | 0.014395, 0/3 | 0.011960, 3/3 | 0.012094, 3/3 | 0.011033, 3/3 |
| total errors/runs | 0/36 | 6/36 | 6/36 | 6/36 |

### New November batches

| flow / type | Nov 26 05:49:18 / 1795672158 | Nov 26 12:17:32 / 1795695452 | Nov 29 12:17:44 / 1795954664 | Nov 30 12:18:46 / 1796041126 |
| --- | --- | --- | --- | --- |
| list_load / movie | 68.091756, 2/3 | 114.839393, 1/3 | 75.296796, 0/3 | 79.158695, 0/3 |
| sort_change / movie | 0.000000, 3/3 | 0.082387, 3/3 | 83.917471, 0/3 | 81.434711, 0/3 |
| info_open / movie | 0.026753, 0/3 | 0.627549, 1/3 | 0.027511, 0/3 | 0.023975, 0/3 |
| get_sources / movie | 0.011175, 0/3 | 0.037992, 0/3 | 0.015768, 0/3 | 0.013234, 0/3 |
| materialise / movie | 0.301815, 0/3 | 0.061430, 0/3 | 0.013660, 0/3 | 0.014102, 0/3 |
| play_materialised / movie | 0.021966, 0/3 | 0.107275, 0/3 | 0.014974, 0/3 | 0.014560, 0/3 |
| list_load / episode | 38.061726, 0/3 | 40.491199, 0/3 | 21.510154, 0/3 | 22.268110, 0/3 |
| sort_change / episode | 32.315371, 0/3 | 35.573569, 0/3 | 21.546193, 0/3 | 22.363990, 0/3 |
| info_open / episode | 0.045601, 0/3 | 0.039350, 3/3 | 0.019766, 0/3 | 0.020543, 0/3 |
| get_sources / episode | 0.022521, 0/3 | 0.018687, 3/3 | 0.010503, 0/3 | 0.011055, 0/3 |
| materialise / episode | 0.026958, 3/3 | 0.022747, 3/3 | 0.016266, 3/3 | 0.141510, 0/3 |
| play_materialised / episode | 0.013852, 3/3 | 0.027727, 3/3 | 0.011819, 3/3 | 0.012388, 0/3 |
| total errors/runs | 11/36 | 17/36 | 6/36 | 0/36 |

### New December batches

| flow / type | Dec 01 12:17:05 / 1796127425 | Dec 02 12:17:04 / 1796213824 | Dec 03 12:17:04 / 1796300224 | Dec 04 12:17:04 / 1796386624 | Dec 05 12:17:04 / 1796473024 |
| --- | --- | --- | --- | --- | --- |
| list_load / movie | 98.827177, 0/3 | 88.956015, 0/3 | 86.930478, 0/3 | 78.187611, 0/3 | 82.412697, 0/3 |
| sort_change / movie | 81.194482, 0/3 | 90.190240, 0/3 | 80.951484, 0/3 | 79.221073, 0/3 | 80.704590, 0/3 |
| info_open / movie | 0.029042, 0/3 | 0.025172, 0/3 | 0.026282, 0/3 | 0.021854, 0/3 | 0.021445, 0/3 |
| get_sources / movie | 0.012991, 0/3 | 0.013393, 0/3 | 0.013499, 0/3 | 0.012090, 0/3 | 0.009974, 0/3 |
| materialise / movie | 0.013522, 0/3 | 0.014606, 0/3 | 0.013444, 0/3 | 0.027792, 3/3 | 0.029983, 3/3 |
| play_materialised / movie | 0.014801, 0/3 | 0.013250, 0/3 | 0.014323, 0/3 | 0.012325, 3/3 | 0.010832, 3/3 |
| list_load / episode | 23.277663, 0/3 | 23.347243, 0/3 | 24.142669, 0/3 | 22.436201, 0/3 | 22.658367, 0/3 |
| sort_change / episode | 23.006931, 0/3 | 23.550711, 0/3 | 24.399448, 0/3 | 22.768304, 0/3 | 23.168650, 0/3 |
| info_open / episode | 0.022802, 0/3 | 0.026797, 0/3 | 0.020578, 0/3 | 0.020655, 0/3 | 0.021785, 0/3 |
| get_sources / episode | 0.013127, 0/3 | 0.012553, 0/3 | 0.012873, 0/3 | 0.012391, 0/3 | 0.013076, 0/3 |
| materialise / episode | 0.012959, 0/3 | 0.013186, 0/3 | 0.012841, 0/3 | 0.012603, 0/3 | 0.012989, 0/3 |
| play_materialised / episode | 0.013624, 0/3 | 0.013233, 0/3 | 0.013179, 0/3 | 0.012195, 0/3 | 0.012505, 0/3 |
| total errors/runs | 0/36 | 0/36 | 0/36 | 6/36 | 6/36 |

### Interpretation

- New errors are **11,17,6,0,0,0,0,6,6 out of36**. Completion/measure exit0
  means a full batch was emitted, not successful playback or a passing guard.
  All nine new guards exit3; latest has six breach series (four browse,
  episode info_open/get_sources), independently of the six movie errors.
- Nov26 early movie list is one success68.091756s, one badge timeout120.046144s,
  then one skip. Sort is one page timeout120.044568s then two skips, giving
  **median0/errors3**, not instantaneous sorting. Its successful movie sample
  fetched52 pages/26 batches; a later attempt fetched75 pages before failing
  on badge batch3. These partial/changing populations are not an84-page speedup.
- Nov26 noon movie list sample3 and all sort samples fail with **curl7/000**,
  not curl28 timeouts. One movie info request also fails curl7. All twelve
  episode info/sources/materialise/play requests return404. The ~82ms sort
  median and ~23ms episode materialise median are failures, not improvements.
- Nov29 episode materialise is one500 and two404; episode play is three404.
  Nov30-Dec3 have zero HTTP errors in the measured36 samples. Dec4/5 instead
  fail **movie materialise500 and movie play400, each3/3**, while episode
  requests succeed. The four selected target IDs are unchanged across all
  nine new completed runs, so identical selection does not prove playability.
  Synthetic `rig_outcome` labels do not establish the real server cause.
  HTTP success alone does not prove valid MediaSources, playable bytes or UI paint.
- Latest movie list/sort82.412697/80.704590s is6.476735/6.148037s slower than
  Nov14 and6.316602/4.620282s slower than Nov25. Shows-root22.658367/23.168650s
  is0.355724/1.234491s slower than Nov14 and2.244131/2.435686s slower than
  Nov25. Movie is below Nov7/8/13, above all four day033 movie-list medians;
  no monotonic improvement follows, and October's failed browse is not a
  valid successful-speed baseline. Request count/load/state also changed.

## Same-population browse components

Each row uses the **same explicit success/failed/skipped population** for
all component means and the total mean, never independently selected medians.
`unmeasured` is unreached/skipped (null), **not measured zero**. The first four
baselines have no components at all. Published sums/status counts reconcile
with the retained data, including failed outcomes containing skipped samples.
Counts in the fan-out column are attempted pages/batches per sample, not
inferred catalogue sizes or individual request maxima.

| run_start | flow/scope | population | pages/batches | channel_items mean | badge_states mean | DOM mean | residual mean | total mean |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1793359027 | all four browse tuples | unknown | unknown | unknown | unknown | unknown | unknown | unknown |
| 1794053824 | all four browse tuples | unknown | unknown | unknown | unknown | unknown | unknown | unknown |
| 1794140228 | all four browse tuples | unknown | unknown | unknown | unknown | unknown | unknown | unknown |
| 1794572228 | all four browse tuples | unknown | unknown | unknown | unknown | unknown | unknown | unknown |
| 1794658629 | list/movies | success n=3 | 83/42 | 38.889180 | 27.834935 | 0.023847 | 9.122930 | 75.870891 |
| 1794658629 | sort/movies | success n=3 | 83/42 | 37.997562 | 27.927153 | 0.025561 | 8.825928 | 74.776204 |
| 1794658629 | list/shows | success n=3 | 49/25 | 11.842390 | 5.319442 | 0.024256 | 5.194448 | 22.380536 |
| 1794658629 | sort/shows | success n=3 | 49/25 | 11.772059 | 5.205041 | 0.023014 | 5.151743 | 22.151857 |
| 1794745030 | list/movies | success n=3 | 83/42 | 40.778087 | 29.315113 | 0.026329 | 9.622419 | 79.741949 |
| 1794745030 | sort/movies | success n=3 | 83/42 | 41.732988 | 29.645348 | 0.024572 | 8.995988 | 80.398897 |
| 1794745030 | list/shows | success n=3 | 49/25 | 13.002830 | 5.717536 | 0.025093 | 5.581137 | 24.326596 |
| 1794745030 | sort/shows | success n=3 | 49/25 | 12.448554 | 5.425870 | 0.023993 | 5.312923 | 23.211340 |
| 1794831428 | list/movies | success n=3 | 83/42 | 40.125701 | 29.738807 | 0.026746 | 6.523839 | 76.415093 |
| 1794831428 | sort/movies | success n=3 | 83/42 | 41.345866 | 30.122997 | 0.025151 | 6.416877 | 77.910891 |
| 1794831428 | list/shows | success n=3 | 49/25 | 12.050127 | 5.240240 | 0.024425 | 3.539872 | 20.854664 |
| 1794831428 | sort/shows | success n=3 | 49/25 | 12.773172 | 5.663980 | 0.024761 | 3.722243 | 22.184156 |
| 1795045297 | list/movies | success n=3 | 83/42 | 38.978285 | 27.572168 | 0.023600 | 6.417702 | 72.991754 |
| 1795045297 | sort/movies | success n=3 | 83/42 | 37.542544 | 26.382915 | 0.023242 | 5.731149 | 69.679849 |
| 1795045297 | list/shows | success n=3 | 49/25 | 11.943294 | 5.067242 | 0.022580 | 3.466619 | 20.499735 |
| 1795045297 | sort/shows | success n=3 | 49/25 | 12.049276 | 5.125681 | 0.023146 | 3.440755 | 20.638858 |
| 1795609113 | list/movies | success n=3 | 84/42 | 40.726551 | 30.410821 | 0.024699 | 6.033874 | 77.195945 |
| 1795609113 | sort/movies | success n=3 | 84/42 | 42.892407 | 30.212305 | 0.023050 | 5.852377 | 78.980139 |
| 1795609113 | list/shows | success n=3 | 49/25 | 12.068955 | 5.125555 | 0.022436 | 3.351086 | 20.568032 |
| 1795609113 | sort/shows | success n=3 | 49/25 | 12.116649 | 5.123659 | 0.021939 | 3.426451 | 20.688698 |
| 1795672158 | list/movies | success n=1 | 52/26 | 30.758645 | 31.618121 | 0.030890 | 5.684100 | 68.091756 |
| 1795672158 | list/movies | failed n=1 | 75/3 | 83.716325 | 30.185118 | unmeasured | 6.144701 | 120.046144 |
| 1795672158 | list/movies | skipped n=1 | 0/0 | unmeasured | unmeasured | unmeasured | unmeasured | unmeasured |
| 1795672158 | sort/movies | failed n=1 | 45/0 | 116.311602 | unmeasured | unmeasured | 3.732966 | 120.044568 |
| 1795672158 | sort/movies | skipped n=2 | 0/0 | unmeasured | unmeasured | unmeasured | unmeasured | unmeasured |
| 1795672158 | list/shows | success n=3 | 49/25 | 22.427870 | 9.952874 | 0.031101 | 5.043368 | 37.455214 |
| 1795672158 | sort/shows | success n=3 | 49/25 | 19.485624 | 17.386625 | 0.031836 | 4.752253 | 41.656338 |
| 1795695452 | list/movies | success n=2 | 84/42 | 57.634124 | 47.331427 | 0.037533 | 10.364601 | 115.367686 |
| 1795695452 | list/movies | failed n=1 | 2/0 | 0.987789 | unmeasured | unmeasured | 0.150168 | 1.137957 |
| 1795695452 | sort/movies | failed n=3 | 1/0 | 0.014731 | unmeasured | unmeasured | 0.068861 | 0.083592 |
| 1795695452 | list/shows | success n=3 | 49/25 | 27.283632 | 10.172491 | 0.041851 | 5.863563 | 43.361538 |
| 1795695452 | sort/shows | success n=3 | 49/25 | 21.690502 | 8.286859 | 0.036949 | 5.111228 | 35.125539 |
| 1795954664 | list/movies | success n=3 | 85/43 | 45.024348 | 29.414543 | 0.024307 | 6.126046 | 80.589244 |
| 1795954664 | sort/movies | success n=3 | 85/43 | 47.749015 | 29.510034 | 0.025014 | 5.399592 | 82.683655 |
| 1795954664 | list/shows | success n=3 | 51/26 | 13.091625 | 5.497431 | 0.023369 | 3.202473 | 21.814899 |
| 1795954664 | sort/shows | success n=3 | 51/26 | 12.940214 | 5.465463 | 0.022849 | 3.183126 | 21.611652 |
| 1796041126 | list/movies | success n=3 | 86/43 | 45.304160 | 30.653884 | 0.024788 | 5.420032 | 81.402864 |
| 1796041126 | sort/movies | success n=3 | 86/43 | 50.115330 | 30.394169 | 0.024171 | 5.563456 | 86.097127 |
| 1796041126 | list/shows | success n=3 | 52/26 | 13.361264 | 5.635015 | 0.024739 | 3.287107 | 22.308126 |
| 1796041126 | sort/shows | success n=3 | 52/26 | 13.625225 | 5.801978 | 0.023738 | 3.389814 | 22.840755 |
| 1796127425 | list/movies | success n=3 | 87/44 | 68.339152 | 31.292695 | 0.023917 | 6.013932 | 105.669696 |
| 1796127425 | sort/movies | success n=3 | 87/44 | 47.198411 | 31.221141 | 0.024698 | 5.682461 | 84.126711 |
| 1796127425 | list/shows | success n=3 | 53/27 | 14.170830 | 5.665960 | 0.024062 | 3.379539 | 23.240391 |
| 1796127425 | sort/shows | success n=3 | 53/27 | 14.063256 | 5.632189 | 0.023238 | 3.365700 | 23.084383 |
| 1796213824 | list/movies | success n=3 | 88/44 | 52.203945 | 31.947508 | 0.025828 | 6.015101 | 90.192382 |
| 1796213824 | sort/movies | success n=3 | 88/44 | 50.461968 | 30.995045 | 0.025519 | 5.616475 | 87.099007 |
| 1796213824 | list/shows | success n=3 | 54/27 | 14.343870 | 5.794023 | 0.023530 | 3.501948 | 23.663372 |
| 1796213824 | sort/shows | success n=3 | 54/27 | 14.391073 | 5.642044 | 0.024329 | 3.415834 | 23.473279 |
| 1796300224 | list/movies | success n=3 | 88/44 | 48.788158 | 31.428257 | 0.025653 | 5.806214 | 86.048281 |
| 1796300224 | sort/movies | success n=3 | 88/44 | 44.805290 | 31.076484 | 0.025274 | 5.617772 | 81.524819 |
| 1796300224 | list/shows | success n=3 | 54/27 | 14.514594 | 6.020305 | 0.027428 | 3.538058 | 24.100385 |
| 1796300224 | sort/shows | success n=3 | 54/27 | 14.888668 | 6.028453 | 0.024668 | 3.763265 | 24.705054 |
| 1796386624 | list/movies | success n=3 | 89/45 | 47.618141 | 30.073962 | 0.023933 | 5.934999 | 83.651035 |
| 1796386624 | sort/movies | success n=3 | 89/45 | 46.105598 | 31.422303 | 0.023174 | 5.461466 | 83.012541 |
| 1796386624 | list/shows | success n=3 | 55/28 | 16.050762 | 5.617587 | 0.022559 | 3.311851 | 25.002760 |
| 1796386624 | sort/shows | success n=3 | 55/28 | 13.874274 | 5.591179 | 0.022986 | 3.327562 | 22.816000 |
| 1796473024 | list/movies | success n=3 | 90/45 | 45.385665 | 31.057000 | 0.024493 | 5.822870 | 82.290028 |
| 1796473024 | sort/movies | success n=3 | 90/45 | 43.434081 | 32.025028 | 0.023919 | 5.440269 | 80.923296 |
| 1796473024 | list/shows | success n=3 | 55/28 | 13.769003 | 5.637037 | 0.023482 | 3.345402 | 22.774924 |
| 1796473024 | sort/shows | success n=3 | 55/28 | 14.019800 | 5.722544 | 0.022571 | 3.345426 | 23.110340 |

### What the components support

Latest fan-out is90 pages/45 badge batches for movies and55/28 for Shows-root,
versus Nov25's84/42 and49/25. Mean movie request stages total76.442665s for
list and75.459109s for sort (~92.9%/93.2% of totals). Latest Shows-root request
stages account for~85.2%/85.4%. They dominate, but server batching already has
owners; this diagnosis does not enqueue that work again.

Page-parser9163950 is in every new executed checkout. Payload preparation
6d021f0 is **absent** from40a2fa0, **present** in038fbc4 and50128f1. Do not
duplicate either. After the payload fix, Nov26 noon residual actually rises
(movie successful list10.364601s; Shows5.863563/5.111228s), alongside slower
requests and failures. Latest residual is movie5.822870/5.440269s and
Shows3.345402/3.345426s. Compared to Nov25's6.033874/5.852377 and
3.351086/3.426451, these are small net reductions despite larger fan-out,
**not a controlled causal estimate** of payload savings. Budget checks,
timestamps, parsing and scratch work remain; not all residual is removable.

## Independent bounds

- **60s request / 120s list:** live env has no override. The Nov26 early movie
  failures finish at120.046144/120.044568s, consistent with list-deadline
  exhaustion plus bookkeeping. Two attempted failures generate three skipped
  samples, not five full timeouts. Nov26 noon curl7 failures are connection
  failures, not budget exhaustion. Largest successful new browse sample is
 119.395956s (Dec1 movie list), only0.604044s below120; latest maximum85.724677s.
  Individual request maxima are not retained; aggregate stage sums/page means
  cannot verify the per-request60s ceiling. Discovery durations61-74s can
  contain several requests plus overhead, not a single request exceeding60s.
- **1410s inner engine budget:** wrapper default outer1500 minus90; new
  completed measure range545-734s, latest652s. No observed engine exhaustion;
  the early Nov26 skips are per-flow timeout skips, not engine-budget skips.
- **1500s outer measurement wall:** default input1800 minus300. No new measure
  exit124 or hard-wall termination. This encloses measurement/discovery, not
  checkout/init, publication, whole wrapper or all Job attempts.
- **5400s Job deadline:** independently read from the live CronJob (Forbid,
  no timeout/budget/sample/deadline env override or envFrom). It is not passed
  as the wrapper's default input. Retained successful Dec3/4/5 Jobs have wall
  spans687/681/666s, succeeded1 each; latest12:17:00-12:28:06 UTC. Nov29's
  failed Job ran00:56:08-01:03:46 (458s) and failed2/backoff exceeded, NOT a
  1500s measurement timeout or a complete flow batch. Latest Pod query is
  empty; no surviving pod logs are claimed. Retry wall is not measurement wall.

No timeout, sample-count, ceiling or Job-deadline relaxation is proposed.

## One nonduplicate fix: select the timestamp backend once

Enqueue **ttfb-loadtime-clock-capability-cache**. Current
`tools/rig-scenarios/47-loadtime-flows.sh:now_s` performs two date capability
probes **on every clock read**, followed by a third date command to obtain
the timestamp on GNU date. `elapsed` calls `now_s` again. A read-only local
probe of the exact current function observed20 reads →60 date processes
(20 `+%N`,40 `+%s.%N`), with finite nondecreasing timestamp output.

At latest retained fan-out, page/badge requests alone total
6*(90+45)+6*(55+28)=**1308**, hence2616 `now_s` calls and7848 GNU date launches,
of which5232 are repeated capability probes. This excludes sample/DOM clocks
and non-browse flows. These are **source-derived operation counts**, not
measured CPU seconds or a claimed5232-process live trace. Clock overhead can
fall both inside measured request-stage intervals (the end-time probe) and
in residual (the next start probe); do not attribute all of it to residual.

Select/probe the high-resolution timestamp backend **once in the parent
engine before timed work**, so command substitutions inherit the choice.
Simply memoizing inside `now_s` loses the cache in `$(now_s)` subshells and
is not a fix. Keep the existing GNU-date timestamp and Python wall-clock
fallback; remove repeated probes, not precision or failure visibility.
Do not redesign monotonic deadline arithmetic, wall-clock semantics, list
parsing, payload partitioning, requests, concurrency, stage accounting,
selection, attribution or ratchet. This is distinct from both already-used
parser/payload fixes and from DB batching, OIDC or new instrumentation.

**Integration Check:** `./scripts/tests/p8-loadtime-daily-workflow.test.sh`
(registered script-test). Extend its real LIVE HTTP fixture through the daily
wrapper → engine → publisher → retained evidence → guard. Trace date/probe
invocations attributable to the engine, including child command substitutions;
exercise BOTH roots and list/sort at small and large multi-page/multi-batch
populations. Assert capability selection is bounded once per engine invocation,
not per timestamp/page/request (red on current source), with exact payloads,
DOM totals and all12 median/run/error tuples unchanged. Run both GNU support
and unsupported `%N`/failing-probe fallback through that same path; finite
positive durations must still reflect delayed HTTP/DOM work and components
must reconcile. Preserve existing parser and one-ID-traversal assertions.
Cover late page/badge failures, per-list expiration with skips, and engine
budget expiry without subsequent requests/DOM. Exercise the real guard, not
a stubbed pass. No flaky speed threshold or helper-only clock test can prove
this integration. Savings must be measured after implementation; none claimed
by this diagnosis.

## Independent successor

Enqueue **ttfb-reduction-035**, no dependencies, not before
**2026-12-06T16:00:00Z** (about+24h from this diagnosis). Read this report first.
Inspect manifests newer than1796473024; bind daily/flow pushes before comparing
all five old baselines, all four day033 batches and these nine completed
batches. Exclude all failed discoveries; distinguish attempted errors from
skips/zero medians and episode versus movie errors. Latest6/36 are movie500/400,
not the old episode failure. Compare same-population stage means and growing
90/45 versus55/28 fan-out. Parser/payload fixes are consumed; test clock-cache
consumption by executed checkout, not current source. Keep60/120,1410,1500 and
Job5400 separate. Append one nonduplicate fix with real integration Check and
independent day036. Neither day034 nor its fix gates this successor.

## Audit result

32 retained manifests;14 newer =9 complete +5 excluded discovery failures.
18 bound batches ×12 tuples ×3 samples;165 measured browse samples +3 skipped;
283 stage sums and300 status counts verified. Maximum additive error
1.4210854715202e-14s. Current instant vector has107 series, identical
labels/values to the latest historical batch, not a new measurement. Raw
snapshots, arithmetic audit and commands are committed in the private hive
change record. This is analytical validation, not a behavioral test pass.
No operator steps, runtime deploy or artifact version change is required.
