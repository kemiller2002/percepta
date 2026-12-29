module Percepta.Adversarial.Tests.Gate

/// 0 only when the unchanged page passed and every machine-addressable fault was detected; 2 when the
/// unchanged page did not pass, so nothing was measured; 3 when a fault was missed.
let exitCode controlComplete (faultsDetected: bool list) =
    if not controlComplete then 2
    elif faultsDetected.IsEmpty || List.contains false faultsDetected then 3
    else 0
