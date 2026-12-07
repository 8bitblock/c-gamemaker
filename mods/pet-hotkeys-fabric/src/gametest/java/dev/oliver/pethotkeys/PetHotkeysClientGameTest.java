package dev.oliver.pethotkeys;

import com.mojang.blaze3d.platform.InputConstants;
import java.util.List;
import java.util.UUID;
import net.fabricmc.api.ModInitializer;
import net.fabricmc.fabric.api.client.gametest.v1.FabricClientGameTest;
import net.fabricmc.fabric.api.client.gametest.v1.context.ClientGameTestContext;
import net.fabricmc.fabric.api.client.gametest.v1.context.TestServerContext;
import net.fabricmc.fabric.api.client.gametest.v1.context.TestSingleplayerContext;
import net.fabricmc.loader.api.FabricLoader;
import net.minecraft.core.BlockPos;
import net.minecraft.server.level.ServerLevel;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.world.entity.EntityReference;
import net.minecraft.world.entity.EntityTypes;
import net.minecraft.world.entity.TamableAnimal;
import net.minecraft.world.entity.ai.attributes.Attributes;
import net.minecraft.world.entity.animal.equine.Horse;
import net.minecraft.world.entity.animal.feline.Cat;
import net.minecraft.world.entity.animal.wolf.Wolf;
import net.minecraft.world.item.ItemStack;
import net.minecraft.world.item.Items;
import net.minecraft.world.level.GameType;
import net.minecraft.world.level.block.Blocks;

/** End-to-end hotkeys against vanilla interaction handling in a disposable world. */
public final class PetHotkeysClientGameTest implements FabricClientGameTest {
    @Override
    public void runTest(ClientGameTestContext context) {
        require(FabricLoader.getInstance().getEntrypointContainers("main", ModInitializer.class).stream()
                .noneMatch(entry -> entry.getProvider().getMetadata().getId().equals("pet_hotkeys")),
                "Pet Hotkeys must not register a common/server initializer");

        try (TestSingleplayerContext singleplayer = context.worldBuilder().create()) {
            TestServerContext server = singleplayer.getServer();
            Fixture fixture = server.computeOnServer(ignored -> setUp(singleplayer.getConnection().getServerPlayer()));
            singleplayer.getConnection().waitForChunksDownload();
            singleplayer.getConnection().waitForClientboundEntityUpdates(EntityTypes.WOLF, EntityTypes.CAT);
            context.waitFor(client -> client.player != null
                    && client.player.getInventory().getItem(1).is(Items.BONE)
                    && client.level.getEntity(fixture.wildWolf()) != null
                    && client.level.getEntity(fixture.ownedCat()) != null);
            context.runOnClient(client -> {
                client.options.pauseOnLostFocus = false;
                require(client.player.getInventory().getSelectedSlot() == 0, "Fixture starts with the sword selected");
            });

            // This is the real registered hotkey. The test does not invoke taming code
            // or supply a server-side mod action; vanilla must process use-entity packets.
            context.getInput().pressKey(InputConstants.KEY_G);
            server.waitFor(ignored -> wolf(singleplayer, fixture.wildWolf()).isTame(), 800);
            singleplayer.getConnection().waitForClientboundEntityUpdates(EntityTypes.WOLF);
            context.waitFor(client -> ((TamableAnimal) client.level.getEntity(fixture.wildWolf())).isTame(), 100);
            context.waitTicks(20);
            server.runOnServer(ignored -> {
                ServerPlayer player = singleplayer.getConnection().getServerPlayer();
                Wolf wolf = wolf(singleplayer, fixture.wildWolf());
                require(wolf.getOwnerReference() != null && wolf.getOwnerReference().matches(player),
                        "Normal taming must assign the real player as owner");
                int remainingBones = player.getInventory().getItem(1).getCount();
                require(remainingBones < 64 && remainingBones > 0, "Survival taming must consume actual bones");
                require(player.getInventory().getSelectedSlot() == 0, "Taming must restore the selected sword slot");
                assertProtectedMobs(singleplayer, fixture);
            });
            context.runOnClient(client -> require(client.player.getInventory().getSelectedSlot() == 0,
                    "Client hotbar selection must be restored after taming"));

            // A newly tamed wolf sits naturally. Stand it and the cat with ordinary
            // empty-hand clicks, then make both sit and stand as a batch.
            context.getInput().pressKey(InputConstants.KEY_J);
            awaitPose(singleplayer, fixture, false);
            context.waitTicks(20);
            context.getInput().pressKey(InputConstants.KEY_H);
            awaitPose(singleplayer, fixture, true);
            context.waitTicks(20);
            context.getInput().pressKey(InputConstants.KEY_J);
            awaitPose(singleplayer, fixture, false);
            context.waitTicks(20);

            server.runOnServer(ignored -> {
                ServerPlayer player = singleplayer.getConnection().getServerPlayer();
                require(player.getInventory().getSelectedSlot() == 0, "Pet commands must restore the selected sword");
                require(player.getInventory().getItem(2).isEmpty(), "Empty-hand clicks must leave the empty slot empty");
                require(player.getInventory().getItem(0).is(Items.IRON_SWORD), "Pet commands must preserve the sword");
                assertProtectedMobs(singleplayer, fixture);
            });
            context.runOnClient(client -> require(client.player.getInventory().getSelectedSlot() == 0,
                    "Client hotbar selection must be restored after sit and stand"));
            context.takeScreenshot("pet-hotkeys-client-interactions");
            verifyHorseTaming(context, singleplayer, fixture);
        }
    }

    private static void verifyHorseTaming(ClientGameTestContext context,
                                         TestSingleplayerContext singleplayer, Fixture previous) {
        TestServerContext server = singleplayer.getServer();
        UUID horseId = server.computeOnServer(ignored -> {
            ServerPlayer player = singleplayer.getConnection().getServerPlayer();
            ServerLevel level = player.level();
            for (UUID id : List.of(previous.wildWolf(), previous.ownedCat(), previous.foreignWolf(),
                    previous.farWolf(), previous.hiddenWolf())) {
                level.getEntity(id).discard();
            }
            for (int y = 100; y <= 103; y++) {
                level.setBlockAndUpdate(new BlockPos(0, y, 1), Blocks.AIR.defaultBlockState());
            }
            player.teleportTo(0.5, 100, 0.5);
            Horse horse = new Horse(EntityTypes.HORSE, level);
            horse.snapTo(2.5, 100, 0.5);
            horse.setOnGround(true);
            horse.setAge(0);
            horse.setTemper(horse.getMaxTemper());
            // The native riding goal still selects a real path and performs the tame
            // roll. A stationary fixture keeps that path safely on our test platform.
            horse.getAttribute(Attributes.MOVEMENT_SPEED).setBaseValue(0);
            horse.setPersistenceRequired();
            level.addFreshEntity(horse);
            require(!horse.isTamed(), "The horse fixture must start untamed");
            require(!horse.isVehicle(), "The horse fixture must start without a rider");
            return horse.getUUID();
        });
        singleplayer.getConnection().waitForClientboundEntityUpdates(EntityTypes.HORSE, EntityTypes.WOLF, EntityTypes.CAT);
        context.waitFor(client -> client.level.getEntity(horseId) instanceof Horse);
        context.getInput().pressKey(InputConstants.KEY_G);
        server.waitFor(ignored -> singleplayer.getConnection().getServerPlayer().getVehicle()
                == singleplayer.getConnection().getServerLevel().getEntity(horseId), 150);
        server.waitFor(ignored -> ((Horse) singleplayer.getConnection().getServerLevel().getEntity(horseId)).isTamed(), 1200);
        server.waitFor(ignored -> !singleplayer.getConnection().getServerPlayer().isPassenger(), 150);
        context.waitTicks(20);
        server.runOnServer(ignored -> {
            ServerPlayer player = singleplayer.getConnection().getServerPlayer();
            Horse horse = (Horse) player.level().getEntity(horseId);
            require(horse.isTamed(), "The vanilla riding goal must tame the horse");
            require(horse.getOwnerReference() != null && horse.getOwnerReference().matches(player),
                    "Riding must assign the real player as the horse's owner");
            require(!horse.isVehicle() && !player.isPassenger(), "The normal sneak input must dismount after taming");
            require(player.getInventory().getSelectedSlot() == 0, "Horse taming must restore the selected sword");
            require(!player.getLastClientInput().shift(), "Server must receive normal input after dismounting");
        });
        context.runOnClient(client -> {
            require(!client.player.isPassenger(), "The client must confirm that dismounting completed");
            require(!client.options.keyShift.isDown() && !client.player.input.keyPresses.shift()
                    && !client.player.getLastSentInput().shift(), "Automatic dismounting must not leave sneak pressed");
            require(client.player.getInventory().getSelectedSlot() == 0, "Horse taming must restore client selection");
        });
        context.getInput().lookAt(context.computeOnClient(client -> client.level.getEntity(horseId).blockPosition()));
        context.waitTick();
        context.takeScreenshot("pet-hotkeys-client-horse");
    }

    private static Fixture setUp(ServerPlayer player) {
        ServerLevel level = player.level();
        for (int x = -8; x <= 8; x++) {
            for (int z = -8; z <= 8; z++) {
                level.setBlockAndUpdate(new BlockPos(x, 99, z), Blocks.STONE.defaultBlockState());
                for (int y = 100; y <= 104; y++) {
                    level.setBlockAndUpdate(new BlockPos(x, y, z), Blocks.AIR.defaultBlockState());
                }
            }
        }
        // The hidden mob remains inside ordinary reach, but this full-height wall
        // blocks interaction from the player's eyes.
        for (int y = 100; y <= 103; y++) {
            level.setBlockAndUpdate(new BlockPos(0, y, 1), Blocks.STONE.defaultBlockState());
        }
        player.teleportTo(0.5, 100, 0.5);
        player.setGameMode(GameType.SURVIVAL);
        player.getInventory().clearContent();
        player.getInventory().setItem(0, new ItemStack(Items.IRON_SWORD));
        player.getInventory().setItem(1, new ItemStack(Items.BONE, 64));
        player.getInventory().setSelectedSlot(0);
        player.inventoryMenu.broadcastChanges();

        Wolf wildWolf = new Wolf(EntityTypes.WOLF, level);
        place(wildWolf, 2.5, 100, 0.5, false);
        Cat cat = new Cat(EntityTypes.CAT, level);
        cat.setTame(true, true);
        cat.setOwner(player);
        cat.setOrderedToSit(true);
        cat.setInSittingPose(true);
        place(cat, -1.5, 100, 0.5, false);

        Wolf foreignWolf = new Wolf(EntityTypes.WOLF, level);
        foreignWolf.setTame(true, true);
        UUID foreignOwner = UUID.randomUUID();
        foreignWolf.setOwnerReference(EntityReference.of(foreignOwner));
        foreignWolf.setOrderedToSit(true);
        foreignWolf.setInSittingPose(true);
        place(foreignWolf, 0.5, 100, -1.5, true);
        Wolf farWolf = new Wolf(EntityTypes.WOLF, level);
        place(farWolf, 7.5, 100, 0.5, true);
        Wolf hiddenWolf = new Wolf(EntityTypes.WOLF, level);
        place(hiddenWolf, 0.5, 100, 2.5, true);
        return new Fixture(wildWolf.getUUID(), cat.getUUID(), foreignWolf.getUUID(), foreignOwner,
                farWolf.getUUID(), hiddenWolf.getUUID());
    }

    private static void place(TamableAnimal pet, double x, double y, double z, boolean noAi) {
        pet.snapTo(x, y, z);
        pet.setOnGround(true);
        pet.setNoAi(noAi);
        // Keep the scenario within reach while allowing the real sitting goal to tick.
        pet.getAttribute(Attributes.MOVEMENT_SPEED).setBaseValue(0);
        pet.setPersistenceRequired();
        ((ServerLevel) pet.level()).addFreshEntity(pet);
    }

    private static void awaitPose(TestSingleplayerContext singleplayer, Fixture fixture, boolean sitting) {
        singleplayer.getServer().waitFor(ignored -> {
            TamableAnimal wolf = wolf(singleplayer, fixture.wildWolf());
            TamableAnimal cat = (TamableAnimal) singleplayer.getConnection().getServerLevel().getEntity(fixture.ownedCat());
            return wolf.isOrderedToSit() == sitting && wolf.isInSittingPose() == sitting
                    && cat.isOrderedToSit() == sitting && cat.isInSittingPose() == sitting;
        }, 300);
        singleplayer.getConnection().waitForClientboundEntityUpdates(EntityTypes.WOLF, EntityTypes.CAT);
    }

    private static void assertProtectedMobs(TestSingleplayerContext singleplayer, Fixture fixture) {
        Wolf foreign = wolf(singleplayer, fixture.foreignWolf());
        require(foreign.getOwnerReference().getUUID().equals(fixture.foreignOwner()), "Other owners must be preserved");
        require(foreign.isOrderedToSit() && foreign.isInSittingPose(), "Other players' pets must remain untouched");
        require(!wolf(singleplayer, fixture.farWolf()).isTame(), "Out-of-reach wolves must not be tamed");
        require(!wolf(singleplayer, fixture.hiddenWolf()).isTame(), "Walls must prevent taming through normal interactions");
    }

    private static Wolf wolf(TestSingleplayerContext singleplayer, UUID id) {
        return (Wolf) singleplayer.getConnection().getServerLevel().getEntity(id);
    }

    private static void require(boolean condition, String message) {
        if (!condition) {
            throw new AssertionError(message);
        }
    }

    private record Fixture(UUID wildWolf, UUID ownedCat, UUID foreignWolf, UUID foreignOwner,
                           UUID farWolf, UUID hiddenWolf) {
    }
}
