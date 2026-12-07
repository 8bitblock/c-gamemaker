int fixtureErases = 0;
bool fixtureKeepFootage = false;
void FixtureEraseFootage(void* recorder)
{
    ++fixtureErases;
    if (!fixtureKeepFootage)
    {
        static_cast<unsigned char*>(recorder)[0x50] = 0;
        *reinterpret_cast<unsigned char*>(evidenceManager + 0x20) = 0;
    }
    if (expireOnWrite) authorized = false;
}

void TestRecordedEvidence()
{
    Scene scene(3); scene.AddPlayerCheats();
    std::array<unsigned char, 64> manager{}, binding{};
    std::array<uintptr_t, 4> devices{Address(scene.objects[1]) + 8, Address(scene.objects[1]),
        Address(scene.objects[2]) + 8, Address(scene.objects[2])};
    evidenceManager = Address(manager); evidenceManagerTable = Address(scene.vtable);
    evidenceRecorderTable = Address(scene.vtable); recorderEraseBinding = Address(binding);
    recorderEraseMethod = reinterpret_cast<uintptr_t>(&FixtureEraseFootage);
    Put(manager, 0, evidenceManagerTable); Put(manager, 8, Address(devices));
    Put(manager, 16, Address(devices) + sizeof(devices)); Put(manager, 24, Address(devices) + sizeof(devices));
    Put(binding, 0, PinId("Erase")); Put(binding, 8, noPayloadInvoker); Put(binding, 16, recorderEraseMethod);
    auto erase = [] { return Invoke(PlayerCheat(RecordedEvidenceProperty, Boolean(false))); };
    auto status = [] { auto result = Invoke(Request()); return Field(Field(Field(Field(result, "entity"), "properties"), RecordedEvidenceProperty), "data").boolean; };
    auto record = [&] { Put(manager, 0x20, uint8_t{1}); Put(scene.objects[1], 0x50, uint8_t{1}); Put(scene.objects[2], 0x50, uint8_t{1}); };
    fixtureErases = 0; fixtureKeepFootage = false; record();
    Check(status(), "recorded evidence is visible before erasure");
    erase(); erase();
    Check(!status() && fixtureErases == 2, "each recording is cleared once and empty requests are idempotent");
    Put(scene.objects[2], 0x50, uint8_t{1});
    Check(status(), "local footage is recognized even after the global flag cleared");
    erase(); Check(!status() && fixtureErases == 3, "local-only footage is erased through its recorder");
    Put(manager, 0x20, uint8_t{1}); erase();
    Check(!status() && fixtureErases == 4, "registered Erase action removes a manager-only recording");
    record(); Put(binding, 0, PinId("Destroy"));
    Reject(erase, "Erase action differs");
    Check(status() && fixtureErases == 4, "Erase never substitutes the recorder's Destroy action");
    Put(binding, 0, PinId("Erase")); std::swap(devices[1], devices[3]);
    Reject(erase, "changed during selection"); std::swap(devices[1], devices[3]);
    Reject([] { Invoke(PlayerCheat(RecordedEvidenceProperty, Boolean(true))); }, "only false");
    fixtureKeepFootage = true; Reject(erase, "still reports footage"); fixtureKeepFootage = false;
    Check(fixtureErases == 6 && status(), "a handler that did not clear evidence is reported without replay");
    expireOnWrite = true; Reject(erase, "authorization expired");
    Check(fixtureErases == 7 && scene.objects[2][0x50] == 1, "cancellation after first device stops subsequent erasures");
    authorized = true; expireOnWrite = false;
    evidenceManager = evidenceManagerTable = evidenceRecorderTable = recorderEraseBinding = recorderEraseMethod = 0;
}
