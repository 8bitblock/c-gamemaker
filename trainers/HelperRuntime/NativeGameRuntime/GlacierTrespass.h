// Included by GlacierNpcDetection.h after its instruction-gate helpers.
// This gate belongs to the local player's zone pass. The outfit-rule evaluator
// itself also has NPC and navigation callers and must keep its original result.
void BindPlayerTrespassGate(NpcPerceptionGate& gate)
{
    Anchor(0x17000D, "498B8C2438070100498BD7E8E3D54300"); // actor manager -> zone controller -> frame tick
    Anchor(0x5ADA67, "0FB68388000000C6838D0000000084C07420488BCBE86F0B00008B8380000000FFC00FBAF01FFE8B88000000898380000000");
    Anchor(0x5AE5E0, "FE8188000000C3"); // engine's outfit-change refresh callback
    Anchor(0x5AE5FB, "488B15BE01BB024C8D2DA701BB02488BC24C8BF148C1E83E488D0D06FEBA02A801"); // local player registry
    Anchor(0x5AE69C, "488B9EA80000004885DB0F84BC020000488D1515A80704488BCBE8154796004885C00F84A402000041837E18004C89A424880000000F97C06641C786890000000000");
    Anchor(0x5AE90E, "4C8D442478C644247800498D56408BF8E86D1EC3FF84C074264180BE8A0000000041C6868900000001750B807C247800750432C0EB02B0014188868A000000488B5BF04883C310483BDE75A6");
    Anchor(0x5AD7B5, "4032FF4038BB89000000745E4038BB8E000000"); // per-actor stimulus gate
    Anchor(0x5AE110, "4538A589000000740E4538A58E000000750540B701EB034032FF450FB6B58A000000");
    Anchor(0x405286, "488B054BA3CD020FB69089000000E96770EBFF"); // ZTrespassingCondition reads ordinary trespass
    BindPerceptionGate(gate, imageBase + 0x5AE90E, 0x17, 0x4C, 0x74, 0xEB);
}

void QueuePlayerTrespassRefresh()
{
    if (!npcManager || !npcManagerVtable || Read<uintptr_t>(npcManager) != npcManagerVtable)
        Fail("Agent 47's area classification requires the current actor manager.");
    const auto controller = Read<uintptr_t>(Offset(npcManager, 0x10738));
    if (!controller) Fail("Agent 47's area classification is unavailable in this mission.");
    const auto flags = Read<std::array<unsigned char, 2>>(Offset(controller, 0x89));
    if (flags[0] > 1 || flags[1] > 1) Fail("The game returned an invalid trespassing state.");
    // A nonzero counter already schedules the game's normal traversal and
    // stimulus updates. Coalesce the request, including when the counter is 255.
    unsigned char observed = 0;
    if (!ComparePlayerHiding(Offset(controller, 0x88), 0, 1, &observed))
        Fail("The game could not queue its area classification refresh.");
}
