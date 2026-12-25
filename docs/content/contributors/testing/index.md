# Test infrastructure

Choose the behaviour you want to verify. Each guide starts with a focused command to run from the repository root.

New checkout? [Set up DevOps](../devops-entry-point.md) first. For project layout and test metadata, see [Contributing to DevOps and tests](../devops-and-tests.md).

## Check a contract

<div class="lc-feature-grid lc-test-grid">

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/brackets.svg" alt="" aria-hidden="true">Unit tests</h3>
<p>Check one rule with a small input and an exact expected result.</p>
<p class="lc-card-action"><a class="lc-button" href="contracts.md#unit-tests">Write a unit test</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/layers.svg" alt="" aria-hidden="true">Integration tests</h3>
<p>Follow a document through a commit, reopen the index and check what a reader sees.</p>
<p class="lc-card-action"><a class="lc-button" href="contracts.md#integration-tests">Test an integration</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/network.svg" alt="" aria-hidden="true">Architecture tests</h3>
<p>Catch an unwanted dependency or a contract in the wrong assembly.</p>
<p class="lc-card-action"><a class="lc-button" href="contracts.md#architecture-tests">Check boundaries</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/binary.svg" alt="" aria-hidden="true">CodecKit</h3>
<p>Reject malformed bytes and prove the reader still points to the original value.</p>
<p class="lc-card-action"><a class="lc-button" href="codeckit.md">Test a codec</a></p>
</section>

</div>

## Explore inputs and histories

<div class="lc-feature-grid lc-test-grid">

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/sliders-horizontal.svg" alt="" aria-hidden="true">Property-based tests</h3>
<p>Generate postings and compare each result with a simple reference model.</p>
<p class="lc-card-action"><a class="lc-button" href="generated.md#property-based-tests">Define a property</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/workflow.svg" alt="" aria-hidden="true">State machines</h3>
<p>Check every step in a sequence of writes, failures, retries and restarts.</p>
<p class="lc-card-action"><a class="lc-button" href="generated.md#state-machines">Model a history</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/waypoints.svg" alt="" aria-hidden="true">Metamorphic tests</h3>
<p>Change how a corpus is indexed and compare the two sets of results.</p>
<p class="lc-card-action"><a class="lc-button" href="generated.md#metamorphic-tests">Compare executions</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/search.svg" alt="" aria-hidden="true">Mutation testing</h3>
<p>Use Stryker locally to find changes to production code that the tests miss.</p>
<p class="lc-card-action"><a class="lc-button" href="mutation.md">Run Stryker</a></p>
</section>

</div>

## Control failures

<div class="lc-feature-grid lc-test-grid">

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/activity.svg" alt="" aria-hidden="true">Concurrency and sync points</h3>
<p>Pause an operation at a known point and prove another can make progress.</p>
<p class="lc-card-action"><a class="lc-button" href="concurrency.md">Schedule a pause</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/database.svg" alt="" aria-hidden="true">Storage and I/O faults</h3>
<p>Inject a partial write, a denied open or a full disk in an isolated directory.</p>
<p class="lc-card-action"><a class="lc-button" href="storage.md">Inject an I/O fault</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/cpu.svg" alt="" aria-hidden="true">Crash recovery</h3>
<p>Check which commit survives process termination or loss of unsynced writes.</p>
<p class="lc-card-action"><a class="lc-button" href="storage.md#crash-recovery">Test recovery</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/list-filter.svg" alt="" aria-hidden="true">Chaos and replay</h3>
<p>Reduce a failing case, save its inputs and run the same failure again.</p>
<p class="lc-card-action"><a class="lc-button" href="chaos.md">Replay a failure</a></p>
</section>

</div>

## Validate a target

<div class="lc-feature-grid lc-test-grid">

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/package.svg" alt="" aria-hidden="true">Native AOT</h3>
<p>Publish a native executable and exercise the compiled code on the target platform.</p>
<p class="lc-card-action"><a class="lc-button" href="targets.md#native-aot">Run native tests</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/settings.svg" alt="" aria-hidden="true">Browser tests</h3>
<p>Test the documentation site and Orchard in Chromium. Exercise WebAssembly indexing in Chromium and Firefox.</p>
<p class="lc-card-action"><a class="lc-button" href="targets.md#browser-tests">Test in a browser</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/brackets.svg" alt="" aria-hidden="true">Generators and analysers</h3>
<p>Check generated mappings and the diagnostics contributors see at build time.</p>
<p class="lc-card-action"><a class="lc-button" href="targets.md#generators-and-analysers">Test compiler tooling</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/layers.svg" alt="" aria-hidden="true">Server tests</h3>
<p>Choose the suite that owns a service contract, an HTTP response or an Orchard integration.</p>
<p class="lc-card-action"><a class="lc-button" href="targets.md#server-tests">Choose a Server suite</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/sliders-horizontal.svg" alt="" aria-hidden="true">Hosting tests</h3>
<p>Check that named indexes resolve their own options and that invalid settings report their configuration path.</p>
<p class="lc-card-action"><a class="lc-button" href="targets.md#hosting-tests">Test hosting</a></p>
</section>

<section class="lc-feature-card">
<h3><img class="lc-feature-icon" src="../../assets/lucide/gauge.svg" alt="" aria-hidden="true">Studio tests</h3>
<p>Drive Studio in a browser and check what each role can see and do.</p>
<p class="lc-card-action"><a class="lc-button" href="targets.md#studio-tests">Test Studio</a></p>
</section>

</div>

## Check the wider impact

Run `./devops test affected` after the focused checks. Use the [suite map](../devops-entry-point.md#test-suites) to check which targets require a browser or a separate publish step. For execution time and allocation comparisons, follow the [benchmarking guide](../benchmarking.md).
