using ErsatzTV.Core.Domain;
using ErsatzTV.Core.Domain.Filler;
using ErsatzTV.Core.Domain.Scheduling;
using ErsatzTV.Core.Scheduling;
using ErsatzTV.Core.Scheduling.BlockScheduling;
using Newtonsoft.Json;
using NUnit.Framework;
using Shouldly;

namespace ErsatzTV.Core.Tests.Scheduling.BlockScheduling;

public static class BlockPlayoutChangeDetectionTests
{
    [TestFixture]
    public class FindUpdatedItems
    {
        // takes playout items, item block keys and effective blocks
        // returns blocks to schedule and playout items to remove

        // test case: nothing has changed

        // test case: block has moved from one time to another time, nothing after
        // test case: block has moved from one time to another time, same block after
        // test case: block has moved from one time to another time, different block with same collection after
        // test case: block was moved from one time to another time, different block with different collection after

        // test case: block was removed, nothing after
        // test case: block was removed, same block after
        // test case: block was removed, different block with same collection after
        // test case: block was removed, different block with different collection after

        // test case: block was added, nothing after
        // test case: block was added, same block after
        // test case: block was added, different block with same collection after
        // test case: block was added, different block with different collection after


        [Test]
        public void Should_Work_When_Nothing_Has_Changed()
        {
            DateTimeOffset dateUpdated = DateTimeOffset.Now;
            List<Block> blocks = Blocks(dateUpdated);
            var template = new Template { Id = 1, DateUpdated = dateUpdated.UtcDateTime };
            var playoutTemplate = new PlayoutTemplate { Id = 10, DateUpdated = dateUpdated.UtcDateTime };

            Block block1 = blocks[0];
            Block block2 = blocks[1];
            var blockKey1 = new BlockKey(block1, template, playoutTemplate);
            var blockKey2 = new BlockKey(block2, template, playoutTemplate);
            var collectionKey1 = CollectionKey.ForBlockItem(block1.Items.Head());
            var collectionKey2 = CollectionKey.ForBlockItem(block2.Items.Head());

            // 9am-9:20am
            PlayoutItem playoutItem1 = PlayoutItem(blockKey1, collectionKey1, GetLocalDate(2024, 1, 17).AddHours(9));
            // 1pm-1:20pm
            PlayoutItem playoutItem2 = PlayoutItem(blockKey2, collectionKey2, GetLocalDate(2024, 1, 17).AddHours(13));

            List<PlayoutItem> playoutItems = [playoutItem1, playoutItem2];
            Dictionary<PlayoutItem, BlockKey> itemBlockKeys =
                new()
                {
                    { playoutItem1, blockKey1 },
                    { playoutItem2, blockKey2 }
                };

            List<EffectiveBlock> effectiveBlocks =
            [
                new(block1, blockKey1, GetLocalDate(2024, 1, 17).AddHours(9), 1),
                new(block2, blockKey2, GetLocalDate(2024, 1, 17).AddHours(13), 2)
            ];

            Map<CollectionKey, string> collectionEtags = LanguageExt.Map<CollectionKey, string>.Empty;
            collectionEtags = collectionEtags.Add(collectionKey1, JsonConvert.SerializeObject(collectionKey1));
            collectionEtags = collectionEtags.Add(collectionKey2, JsonConvert.SerializeObject(collectionKey2));

            var buildStart = GetLocalDate(2024, 1, 17);
            Tuple<List<EffectiveBlock>, List<PlayoutItem>> result = BlockPlayoutChangeDetection.FindUpdatedItems(
                buildStart,
                playoutItems,
                itemBlockKeys,
                effectiveBlocks,
                collectionEtags);

            // nothing to schedule
            result.Item1.Count.ShouldBe(0);

            // do not need to remove any playout items or history
            result.Item2.Count.ShouldBe(0);
        }

        [Test]
        public void Should_Not_Remove_Items_From_Outside_The_Scheduling_Window()
        {
            // This test demonstrates a bug where playout items from the past are removed
            // because their generating block is not in the current scheduling window.

            DateTimeOffset dateUpdated = DateTimeOffset.Now;
            List<Block> blocks = Blocks(dateUpdated);
            var template1 = new Template { Id = 1, DateUpdated = dateUpdated.UtcDateTime };
            var playoutTemplate1 = new PlayoutTemplate { Id = 10, DateUpdated = dateUpdated.UtcDateTime };

            var template2 = new Template { Id = 2, DateUpdated = dateUpdated.UtcDateTime };
            var playoutTemplate2 = new PlayoutTemplate { Id = 20, DateUpdated = dateUpdated.UtcDateTime };

            Block block1 = blocks[0]; // Yesterday's block
            Block block2 = blocks[1]; // Today's block

            var blockKey1 = new BlockKey(block1, template1, playoutTemplate1);
            var blockKey2 = new BlockKey(block2, template2, playoutTemplate2);

            var collectionKey1 = CollectionKey.ForBlockItem(block1.Items.Head());
            var collectionKey2 = CollectionKey.ForBlockItem(block2.Items.Head());

            // Playout item from yesterday
            PlayoutItem playoutItem1 = PlayoutItem(blockKey1, collectionKey1, GetLocalDate(2024, 1, 17).AddHours(9));

            List<PlayoutItem> playoutItems = [playoutItem1];
            Dictionary<PlayoutItem, BlockKey> itemBlockKeys =
                new()
                {
                    { playoutItem1, blockKey1 }
                };

            // Effective blocks for today - does not include yesterday's block
            List<EffectiveBlock> effectiveBlocks =
            [
                new(block2, blockKey2, GetLocalDate(2024, 1, 18).AddHours(9), 1)
            ];

            Map<CollectionKey, string> collectionEtags = LanguageExt.Map<CollectionKey, string>.Empty;
            collectionEtags = collectionEtags.Add(collectionKey1, JsonConvert.SerializeObject(collectionKey1));
            collectionEtags = collectionEtags.Add(collectionKey2, JsonConvert.SerializeObject(collectionKey2));

            var buildStart = GetLocalDate(2024, 1, 18);
            Tuple<List<EffectiveBlock>, List<PlayoutItem>> result = BlockPlayoutChangeDetection.FindUpdatedItems(
                buildStart,
                playoutItems,
                itemBlockKeys,
                effectiveBlocks,
                collectionEtags);

            // should schedule today's block
            result.Item1.Count.ShouldBe(1);
            result.Item1.Head().Block.ShouldBe(block2);

            // should NOT remove yesterday's item
            result.Item2.Count.ShouldBe(0);
        }

        [Test]
        public void Should_Reschedule_Following_Blocks_When_A_Collection_Changes()
        {
            // A collection change reschedules its block. With StopScheduling = AfterDurationEnd, the
            // rescheduled block can now run past its end, so the different block after it must be
            // rescheduled too; otherwise that block keeps its old items and the two overlap.
            // The block before the change is untouched.

            DateTimeOffset dateUpdated = DateTimeOffset.Now;
            List<Block> blocks = Blocks(dateUpdated);
            var template = new Template { Id = 1, DateUpdated = dateUpdated.UtcDateTime };
            var playoutTemplate = new PlayoutTemplate { Id = 10, DateUpdated = dateUpdated.UtcDateTime };

            Block blockA = blocks[0];
            Block blockB = blocks[1];
            Block blockC = blocks[2];
            var blockKeyA = new BlockKey(blockA, template, playoutTemplate);
            var blockKeyB = new BlockKey(blockB, template, playoutTemplate);
            var blockKeyC = new BlockKey(blockC, template, playoutTemplate);
            var collectionKeyA = CollectionKey.ForBlockItem(blockA.Items.Head());
            var collectionKeyB = CollectionKey.ForBlockItem(blockB.Items.Head());
            var collectionKeyC = CollectionKey.ForBlockItem(blockC.Items.Head());

            DateTimeOffset day = GetLocalDate(2024, 1, 17);
            // 8am C (unchanged), 9am A (collection changed), 9:30am B (unchanged)
            PlayoutItem itemC = PlayoutItem(blockKeyC, collectionKeyC, day.AddHours(8), 1);
            PlayoutItem itemA = PlayoutItem(blockKeyA, collectionKeyA, day.AddHours(9), 2);
            PlayoutItem itemB = PlayoutItem(blockKeyB, collectionKeyB, day.AddHours(9).AddMinutes(30), 3);

            List<PlayoutItem> playoutItems = [itemC, itemA, itemB];
            Dictionary<PlayoutItem, BlockKey> itemBlockKeys =
                new()
                {
                    { itemC, blockKeyC },
                    { itemA, blockKeyA },
                    { itemB, blockKeyB }
                };

            var effectiveC = new EffectiveBlock(blockC, blockKeyC, day.AddHours(8), 1);
            var effectiveA = new EffectiveBlock(blockA, blockKeyA, day.AddHours(9), 2);
            var effectiveB = new EffectiveBlock(blockB, blockKeyB, day.AddHours(9).AddMinutes(30), 3);
            List<EffectiveBlock> effectiveBlocks = [effectiveC, effectiveA, effectiveB];

            Map<CollectionKey, string> collectionEtags = LanguageExt.Map<CollectionKey, string>.Empty;
            collectionEtags = collectionEtags.Add(collectionKeyA, "changed");
            collectionEtags = collectionEtags.Add(collectionKeyB, JsonConvert.SerializeObject(collectionKeyB));
            collectionEtags = collectionEtags.Add(collectionKeyC, JsonConvert.SerializeObject(collectionKeyC));

            Tuple<List<EffectiveBlock>, List<PlayoutItem>> result = BlockPlayoutChangeDetection.FindUpdatedItems(
                day,
                playoutItems,
                itemBlockKeys,
                effectiveBlocks,
                collectionEtags);

            // A and the block after it are rescheduled, in start order; C is not
            result.Item1.ShouldBe([effectiveA, effectiveB]);

            // A's and B's old items are removed; C's is kept
            result.Item2.Select(i => i.Id).OrderBy(id => id).ShouldBe([2, 3]);
        }

        [Test]
        public void Should_Remove_Default_Filler_After_A_Rescheduled_Block()
        {
            // Default (deco) filler fills the gaps between items and has no block key. Once the
            // blocks after a change are rescheduled, the gaps move, so the old filler after the
            // earliest rescheduled block must go (the builder fills the new gaps); filler before
            // it stays.

            DateTimeOffset dateUpdated = DateTimeOffset.Now;
            List<Block> blocks = Blocks(dateUpdated);
            var template = new Template { Id = 1, DateUpdated = dateUpdated.UtcDateTime };
            var playoutTemplate = new PlayoutTemplate { Id = 10, DateUpdated = dateUpdated.UtcDateTime };

            Block blockA = blocks[0];
            Block blockB = blocks[1];
            Block blockC = blocks[2];
            var blockKeyA = new BlockKey(blockA, template, playoutTemplate);
            var blockKeyB = new BlockKey(blockB, template, playoutTemplate);
            var blockKeyC = new BlockKey(blockC, template, playoutTemplate);
            var collectionKeyA = CollectionKey.ForBlockItem(blockA.Items.Head());
            var collectionKeyB = CollectionKey.ForBlockItem(blockB.Items.Head());
            var collectionKeyC = CollectionKey.ForBlockItem(blockC.Items.Head());

            DateTimeOffset day = GetLocalDate(2024, 1, 17);
            // 8am C (unchanged), 9am A (collection changed), 9:30am B (unchanged); each 20 minutes,
            // with default filler in the gaps after C (8:20) and after A (9:20) and B (9:50)
            PlayoutItem itemC = PlayoutItem(blockKeyC, collectionKeyC, day.AddHours(8), 1);
            PlayoutItem itemA = PlayoutItem(blockKeyA, collectionKeyA, day.AddHours(9), 2);
            PlayoutItem itemB = PlayoutItem(blockKeyB, collectionKeyB, day.AddHours(9).AddMinutes(30), 3);
            PlayoutItem fillerAfterC = DefaultFiller(day.AddHours(8).AddMinutes(20), 4);
            PlayoutItem fillerAfterA = DefaultFiller(day.AddHours(9).AddMinutes(20), 5);
            PlayoutItem fillerAfterB = DefaultFiller(day.AddHours(9).AddMinutes(50), 6);

            List<PlayoutItem> playoutItems = [itemC, fillerAfterC, itemA, fillerAfterA, itemB, fillerAfterB];
            Dictionary<PlayoutItem, BlockKey> itemBlockKeys =
                new()
                {
                    { itemC, blockKeyC },
                    { itemA, blockKeyA },
                    { itemB, blockKeyB }
                };

            List<EffectiveBlock> effectiveBlocks =
            [
                new(blockC, blockKeyC, day.AddHours(8), 1),
                new(blockA, blockKeyA, day.AddHours(9), 2),
                new(blockB, blockKeyB, day.AddHours(9).AddMinutes(30), 3)
            ];

            Map<CollectionKey, string> collectionEtags = LanguageExt.Map<CollectionKey, string>.Empty;
            collectionEtags = collectionEtags.Add(collectionKeyA, "changed");
            collectionEtags = collectionEtags.Add(collectionKeyB, JsonConvert.SerializeObject(collectionKeyB));
            collectionEtags = collectionEtags.Add(collectionKeyC, JsonConvert.SerializeObject(collectionKeyC));

            Tuple<List<EffectiveBlock>, List<PlayoutItem>> result = BlockPlayoutChangeDetection.FindUpdatedItems(
                day,
                playoutItems,
                itemBlockKeys,
                effectiveBlocks,
                collectionEtags);

            // A, B and the filler after A and B are removed; C and the filler after C are kept
            result.Item2.Select(i => i.Id).OrderBy(id => id).ShouldBe([2, 3, 5, 6]);
        }

        [Test]
        public void Should_Keep_Default_Filler_When_Nothing_Is_Rescheduled()
        {
            DateTimeOffset dateUpdated = DateTimeOffset.Now;
            List<Block> blocks = Blocks(dateUpdated);
            var template = new Template { Id = 1, DateUpdated = dateUpdated.UtcDateTime };
            var playoutTemplate = new PlayoutTemplate { Id = 10, DateUpdated = dateUpdated.UtcDateTime };

            Block blockA = blocks[0];
            var blockKeyA = new BlockKey(blockA, template, playoutTemplate);
            var collectionKeyA = CollectionKey.ForBlockItem(blockA.Items.Head());

            DateTimeOffset day = GetLocalDate(2024, 1, 17);
            PlayoutItem itemA = PlayoutItem(blockKeyA, collectionKeyA, day.AddHours(9), 1);
            PlayoutItem filler = DefaultFiller(day.AddHours(9).AddMinutes(20), 2);

            List<PlayoutItem> playoutItems = [itemA, filler];
            Dictionary<PlayoutItem, BlockKey> itemBlockKeys = new() { { itemA, blockKeyA } };
            List<EffectiveBlock> effectiveBlocks = [new(blockA, blockKeyA, day.AddHours(9), 1)];

            Map<CollectionKey, string> collectionEtags = LanguageExt.Map<CollectionKey, string>.Empty;
            collectionEtags = collectionEtags.Add(collectionKeyA, JsonConvert.SerializeObject(collectionKeyA));

            Tuple<List<EffectiveBlock>, List<PlayoutItem>> result = BlockPlayoutChangeDetection.FindUpdatedItems(
                day,
                playoutItems,
                itemBlockKeys,
                effectiveBlocks,
                collectionEtags);

            result.Item1.Count.ShouldBe(0);
            result.Item2.Count.ShouldBe(0);
        }

        [Test]
        public void Should_Return_Blocks_To_Schedule_In_Start_Order()
        {
            // The builder schedules the returned blocks in the order given, carrying the current
            // time from one to the next, so they must come back in start order. Here the later
            // block is found first (its collection changed) and the earlier one second (its block
            // key is new, e.g. the template was edited).

            DateTimeOffset dateUpdated = DateTimeOffset.Now;
            List<Block> blocks = Blocks(dateUpdated);
            var template = new Template { Id = 1, DateUpdated = dateUpdated.UtcDateTime };
            var playoutTemplate = new PlayoutTemplate { Id = 10, DateUpdated = dateUpdated.UtcDateTime };
            var editedTemplate = new PlayoutTemplate { Id = 10, DateUpdated = dateUpdated.UtcDateTime.AddMinutes(1) };

            Block blockA = blocks[0];
            Block blockB = blocks[1];
            var oldKeyA = new BlockKey(blockA, template, playoutTemplate);
            var newKeyA = new BlockKey(blockA, template, editedTemplate);
            var blockKeyB = new BlockKey(blockB, template, playoutTemplate);
            var collectionKeyA = CollectionKey.ForBlockItem(blockA.Items.Head());
            var collectionKeyB = CollectionKey.ForBlockItem(blockB.Items.Head());

            DateTimeOffset day = GetLocalDate(2024, 1, 17);
            PlayoutItem itemA = PlayoutItem(oldKeyA, collectionKeyA, day.AddHours(9), 1);
            PlayoutItem itemB = PlayoutItem(blockKeyB, collectionKeyB, day.AddHours(13), 2);

            List<PlayoutItem> playoutItems = [itemA, itemB];
            Dictionary<PlayoutItem, BlockKey> itemBlockKeys =
                new()
                {
                    { itemA, oldKeyA },
                    { itemB, blockKeyB }
                };

            var effectiveA = new EffectiveBlock(blockA, newKeyA, day.AddHours(9), 1);
            var effectiveB = new EffectiveBlock(blockB, blockKeyB, day.AddHours(13), 2);
            List<EffectiveBlock> effectiveBlocks = [effectiveA, effectiveB];

            Map<CollectionKey, string> collectionEtags = LanguageExt.Map<CollectionKey, string>.Empty;
            collectionEtags = collectionEtags.Add(collectionKeyA, JsonConvert.SerializeObject(collectionKeyA));
            collectionEtags = collectionEtags.Add(collectionKeyB, "changed");

            Tuple<List<EffectiveBlock>, List<PlayoutItem>> result = BlockPlayoutChangeDetection.FindUpdatedItems(
                day,
                playoutItems,
                itemBlockKeys,
                effectiveBlocks,
                collectionEtags);

            result.Item1.ShouldBe([effectiveA, effectiveB]);
        }

        private static List<Block> Blocks(DateTimeOffset dateUpdated)
        {
            List<Block> blocks =
            [
                // SHOW A
                new()
                {
                    Id = 1,
                    Items =
                    [
                        new BlockItem
                        {
                            Id = 1,
                            Index = 1,
                            BlockId = 1,
                            CollectionType = CollectionType.TelevisionShow,
                            MediaItemId = 1,
                            PlaybackOrder = PlaybackOrder.Chronological
                        }
                    ],
                    DateUpdated = dateUpdated.UtcDateTime
                },
                // SHOW B
                new()
                {
                    Id = 2,
                    Items =
                    [
                        new BlockItem
                        {
                            Id = 2,
                            Index = 1,
                            BlockId = 2,
                            CollectionType = CollectionType.TelevisionShow,
                            MediaItemId = 2,
                            PlaybackOrder = PlaybackOrder.Chronological
                        }
                    ],
                    DateUpdated = dateUpdated.UtcDateTime
                },
                // SHOW C
                new()
                {
                    Id = 3,
                    Items =
                    [
                        new BlockItem
                        {
                            Id = 3,
                            Index = 1,
                            BlockId = 3,
                            CollectionType = CollectionType.TelevisionShow,
                            MediaItemId = 3,
                            PlaybackOrder = PlaybackOrder.Chronological
                        }
                    ],
                    DateUpdated = dateUpdated.UtcDateTime
                }
            ];

            foreach (Block block in blocks)
            {
                foreach (BlockItem blockItem in block.Items)
                {
                    blockItem.Block = block;
                }
            }

            return blocks;
        }

        private static PlayoutItem PlayoutItem(
            BlockKey blockKey,
            CollectionKey collectionKey,
            DateTimeOffset start,
            int id = 0) =>
            new()
            {
                Id = id,
                Start = start.UtcDateTime,
                Finish = start.UtcDateTime.AddMinutes(20),
                BlockKey = JsonConvert.SerializeObject(blockKey),
                CollectionKey = JsonConvert.SerializeObject(collectionKey),
                CollectionEtag = JsonConvert.SerializeObject(collectionKey)
            };

        private static PlayoutItem DefaultFiller(DateTimeOffset start, int id) =>
            new()
            {
                Id = id,
                Start = start.UtcDateTime,
                Finish = start.UtcDateTime.AddMinutes(5),
                FillerKind = FillerKind.DecoDefault
            };

        private static DateTimeOffset GetLocalDate(int year, int month, int day) =>
            new(year, month, day, 0, 0, 0, TimeSpan.FromHours(-6));
    }
}
