// FastEndpoints keeps its JsonSerializerOptions in one static field for the process: every MapFastEndpoints replaces
// them with a copy of its host's JsonOptions and then goes on changing them. Two hosts starting side by side take each
// other's, and the second change fails ("This JsonSerializerOptions instance is read-only…") once the other host has
// served a request. So the test classes of this assembly, most of which start a host, run one after another; the
// assembly takes a few seconds, and a new class cannot forget to join.
// The other static, the service resolver of the last mapped host, is what Factory.Create uses: see MappedEndpointTests.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
