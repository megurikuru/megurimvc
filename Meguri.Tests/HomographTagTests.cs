using System.Security.Claims;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Post;
using Meguri.ViewModels.Tag;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Meguri.Tests {
    public class HomographTagTests {
        [Fact]
        public async Task ResolveOrCreateTagsAsync_CanCreateMultipleHomographConceptsWithSameNormalizedText() {
            await using var db = CreateDatabase();
            var tagService = new TagService(db);

            var firstBatch = await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "アニメ作品Aのミカリ" }],
                userId: "user1",
                languageCode: "ja");

            var secondBatch = await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "アニメ作品Bのミカリ" }],
                userId: "user1",
                languageCode: "ja");

            var tagA = Assert.Single(firstBatch);
            var tagB = Assert.Single(secondBatch);

            Assert.NotEqual(tagA.TagConceptId, tagB.TagConceptId);
            Assert.Equal("ミカリ", tagA.NormalizedText);
            Assert.Equal("ミカリ", tagB.NormalizedText);

            var concepts = await db.TagConcepts.OrderBy(tc => tc.Id).ToListAsync();
            Assert.Equal(2, concepts.Count);
            Assert.Equal("アニメ作品Aのミカリ", concepts[0].Description);
            Assert.Equal("アニメ作品Bのミカリ", concepts[1].Description);
        }

        [Fact]
        public async Task ResolveOrCreateTagsAsync_And_PostAddTag_SelectSpecificHomographAndAllowBothOnCrossoverPost() {
            await using var db = CreateDatabase();
            var tagService = new TagService(db);

            var tagA = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "アニメ作品A" }],
                userId: "owner",
                languageCode: "ja")).Single();
            var tagB = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "アニメ作品B" }],
                userId: "owner",
                languageCode: "ja")).Single();

            // Resolve with explicit ConceptIds (including a duplicate of concept A which should be deduplicated)
            var resolved = await tagService.ResolveOrCreateTagsAsync(
                [
                    new TagInputItem { Text = "ミカリ", ConceptId = tagA.TagConceptId },
                    new TagInputItem { Text = "ミカリ", ConceptId = tagB.TagConceptId },
                    new TagInputItem { Text = "ミカリ", ConceptId = tagA.TagConceptId }
                ],
                userId: "owner",
                languageCode: "ja");

            Assert.Equal(2, resolved.Count);
            Assert.Equal(
                new[] { tagA.TagConceptId, tagB.TagConceptId }.OrderBy(id => id),
                resolved.Select(t => t.TagConceptId).OrderBy(id => id));

            // Create a post initially with concept A, then add concept B via PostController.AddTag
            var post = new Post {
                Id = 10,
                UserId = "owner",
                FandomId = 1,
                Subject = "クロスオーバー",
                Body = "本文",
                IsPublic = true
            };
            db.Posts.Add(post);
            db.PostTags.Add(new PostTag { PostId = post.Id, TagId = tagA.Id, TagConceptId = tagA.TagConceptId });
            await db.SaveChangesAsync();

            var postController = CreatePostController(db, tagService, "owner");

            // Adding the other homograph concept B succeeds on the same post
            var redirect = Assert.IsType<RedirectToActionResult>(
                await postController.AddTag(post.Id, "ミカリ", conceptId: tagB.TagConceptId));
            Assert.Equal("Details", redirect.ActionName);

            // Adding concept A again does not create a duplicate PostTag
            await postController.AddTag(post.Id, "ミカリ", conceptId: tagA.TagConceptId);

            var attachedConceptIds = await db.PostTags
                .Where(pt => pt.PostId == post.Id)
                .Select(pt => pt.TagConceptId)
                .OrderBy(id => id)
                .ToListAsync();

            Assert.Equal(new[] { tagA.TagConceptId, tagB.TagConceptId }.OrderBy(id => id), attachedConceptIds);
        }

        [Fact]
        public async Task ResolveOrCreateTagsAsync_And_SearchTagsAsync_PreferFandomUsageAndProvideFallbackHints() {
            await using var db = CreateDatabase();
            db.Fandoms.Add(new Fandom { Id = 2, Name = "Anime B Fandom" });
            await db.SaveChangesAsync();

            var tagService = new TagService(db);

            // Concept A has no manual Description, but has a broader concept "作品A"
            var workATag = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "作品A" }], userId: "owner", languageCode: "ja")).Single();
            var mikariA = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true }], userId: "owner", languageCode: "ja")).Single();
            db.TagRelationships.Add(new TagRelationship {
                SubjectConceptId = mikariA.TagConceptId,
                ObjectConceptId = workATag.TagConceptId,
                Predicate = "broader"
            });

            // Concept B has an explicit Description "アニメ作品Bのヒロイン"
            var mikariB = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "アニメ作品Bのヒロイン" }],
                userId: "owner",
                languageCode: "ja")).Single();

            // Concept A is used twice in Fandom 1; Concept B is used once in Fandom 2
            db.Posts.AddRange(
                new Post { Id = 1, UserId = "owner", FandomId = 1, Subject = "A1", Body = "B", IsPublic = true },
                new Post { Id = 2, UserId = "owner", FandomId = 1, Subject = "A2", Body = "B", IsPublic = true },
                new Post { Id = 3, UserId = "owner", FandomId = 2, Subject = "B1", Body = "B", IsPublic = true });
            db.PostTags.AddRange(
                new PostTag { PostId = 1, TagId = mikariA.Id, TagConceptId = mikariA.TagConceptId },
                new PostTag { PostId = 2, TagId = mikariA.Id, TagConceptId = mikariA.TagConceptId },
                new PostTag { PostId = 3, TagId = mikariB.Id, TagConceptId = mikariB.TagConceptId });
            await db.SaveChangesAsync();

            // Free-text resolution without ConceptId chooses the concept used in the target fandom
            var resolvedInFandom2 = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ" }], userId: "owner", fandomId: 2, languageCode: "ja")).Single();
            Assert.Equal(mikariB.TagConceptId, resolvedInFandom2.TagConceptId);

            var resolvedInFandom1 = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ" }], userId: "owner", fandomId: 1, languageCode: "ja")).Single();
            Assert.Equal(mikariA.TagConceptId, resolvedInFandom1.TagConceptId);

            // Search in Fandom 2 ranks Concept B first and includes both manual and auto-generated hints
            var suggestions = await tagService.SearchTagsAsync("ミカリ", maxResults: 10, fandomId: 2);
            Assert.Equal(2, suggestions.Count);
            Assert.Equal(mikariB.TagConceptId, suggestions[0].ConceptId);
            Assert.Equal("アニメ作品Bのヒロイン", suggestions[0].Hint);
            Assert.Equal(mikariA.TagConceptId, suggestions[1].ConceptId);
            Assert.Contains("作品A", suggestions[1].Hint);
        }

        [Fact]
        public async Task TagController_AddSynonym_DoesNotAutoMergeOtherConceptsWithSameText() {
            await using var db = CreateDatabase();
            var tagService = new TagService(db);
            var controller = CreateTagController(db, tagService, "owner");

            var conceptATag = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "作品A" }],
                userId: "owner",
                languageCode: "ja")).Single();
            var conceptBTag = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "Mikari", CreateNewConcept = true, Description = "作品B" }],
                userId: "owner",
                languageCode: "en")).Single();

            var result = await controller.AddSynonym(conceptATag.TagConceptId, "Mikari");
            Assert.IsType<RedirectToActionResult>(result);

            // Both concepts still exist independently, and Concept A now also has "Mikari"
            Assert.True(await db.TagConcepts.AnyAsync(tc => tc.Id == conceptATag.TagConceptId));
            Assert.True(await db.TagConcepts.AnyAsync(tc => tc.Id == conceptBTag.TagConceptId));

            var conceptATags = await db.Tags
                .Where(t => t.TagConceptId == conceptATag.TagConceptId)
                .Select(t => t.TagText)
                .OrderBy(t => t)
                .ToListAsync();
            Assert.Equal(new[] { "Mikari", "ミカリ" }, conceptATags);
        }

        [Fact]
        public async Task TagController_MergeConcept_MergesHomographsSafelyAndEnforcesOwnership() {
            await using var db = CreateDatabase();
            var tagService = new TagService(db);

            var tagA = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "作品A" }],
                userId: "owner",
                languageCode: "ja")).Single();
            var tagB = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "作品B" }],
                userId: "other-user",
                languageCode: "ja")).Single();
            var relatedTag = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "コスプレ" }],
                userId: "owner",
                languageCode: "ja")).Single();

            var ownerController = CreateTagController(db, tagService, "owner");

            // Cannot merge a concept owned by another user
            await ownerController.MergeConcept(tagA.TagConceptId, tagB.TagConceptId);
            Assert.True(await db.TagConcepts.AnyAsync(tc => tc.Id == tagB.TagConceptId));
            Assert.NotNull(ownerController.TempData["MergeError"]);

            // Transfer ownership of concept B to "owner", add English synonym & relationships, and attach posts
            var conceptB = await db.TagConcepts.SingleAsync(tc => tc.Id == tagB.TagConceptId);
            conceptB.UserId = "owner";
            await ownerController.AddSynonym(tagB.TagConceptId, "Mikari");

            db.TagRelationships.AddRange(
                new TagRelationship {
                    SubjectConceptId = tagB.TagConceptId,
                    ObjectConceptId = relatedTag.TagConceptId,
                    Predicate = "related"
                },
                new TagRelationship {
                    SubjectConceptId = tagB.TagConceptId,
                    ObjectConceptId = tagA.TagConceptId,
                    Predicate = "related"
                });

            db.Posts.AddRange(
                new Post { Id = 1, UserId = "owner", FandomId = 1, Subject = "Post A", Body = "B", IsPublic = true },
                new Post { Id = 2, UserId = "owner", FandomId = 1, Subject = "Post B", Body = "B", IsPublic = true },
                new Post { Id = 3, UserId = "owner", FandomId = 1, Subject = "Post Both", Body = "B", IsPublic = true });

            db.PostTags.AddRange(
                new PostTag { PostId = 1, TagId = tagA.Id, TagConceptId = tagA.TagConceptId },
                new PostTag { PostId = 2, TagId = tagB.Id, TagConceptId = tagB.TagConceptId },
                new PostTag { PostId = 3, TagId = tagA.Id, TagConceptId = tagA.TagConceptId },
                new PostTag { PostId = 3, TagId = tagB.Id, TagConceptId = tagB.TagConceptId });
            await db.SaveChangesAsync();

            var mergeController = CreateTagController(db, tagService, "owner");
            var mergeResult = Assert.IsType<RedirectToActionResult>(
                await mergeController.MergeConcept(tagA.TagConceptId, tagB.TagConceptId));
            Assert.Equal("Disambiguation", mergeResult.ActionName);

            // Source concept B is deleted; target concept A remains
            Assert.False(await db.TagConcepts.AnyAsync(tc => tc.Id == tagB.TagConceptId));
            Assert.True(await db.TagConcepts.AnyAsync(tc => tc.Id == tagA.TagConceptId));

            // Target concept A has "ミカリ" (single normalized entry) and "Mikari"
            var remainingTags = await db.Tags
                .Where(t => t.TagConceptId == tagA.TagConceptId)
                .OrderBy(t => t.NormalizedText)
                .ToListAsync();
            Assert.Equal(2, remainingTags.Count);
            Assert.Equal(new[] { "mikari", "ミカリ" }, remainingTags.Select(t => t.NormalizedText).ToArray());

            // All three posts now point to Concept A without duplicate PostTags on Post 3
            var postTags = await db.PostTags.OrderBy(pt => pt.PostId).ToListAsync();
            Assert.Equal(3, postTags.Count);
            Assert.All(postTags, pt => Assert.Equal(tagA.TagConceptId, pt.TagConceptId));
            Assert.Equal(new long[] { 1, 2, 3 }, postTags.Select(pt => pt.PostId).ToArray());

            // Relationship to "コスプレ" was transferred to Concept A, and self-loop was discarded
            var rel = Assert.Single(await db.TagRelationships.ToListAsync());
            Assert.Equal(tagA.TagConceptId, rel.SubjectConceptId);
            Assert.Equal(relatedTag.TagConceptId, rel.ObjectConceptId);
        }

        [Fact]
        public async Task PostIndex_And_TagDetails_DistinguishHomographConcepts() {
            await using var db = CreateDatabase();
            var tagService = new TagService(db);

            var tagA = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "アニメ作品A" }],
                userId: "owner",
                languageCode: "ja")).Single();
            var tagB = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "アニメ作品B" }],
                userId: "owner",
                languageCode: "ja")).Single();

            db.Posts.AddRange(
                new Post { Id = 1, UserId = "owner", FandomId = 1, Subject = "Post A", Body = "B", IsPublic = true },
                new Post { Id = 2, UserId = "owner", FandomId = 1, Subject = "Post B", Body = "B", IsPublic = true });
            db.PostTags.AddRange(
                new PostTag { PostId = 1, TagId = tagA.Id, TagConceptId = tagA.TagConceptId },
                new PostTag { PostId = 2, TagId = tagB.Id, TagConceptId = tagB.TagConceptId });
            await db.SaveChangesAsync();

            var postController = CreatePostController(db, tagService);

            // Filtering by tagConceptId returns only the matching concept's posts
            var viewA = Assert.IsType<ViewResult>(await postController.Index(null, "ミカリ", null, null, tagA.TagConceptId));
            var modelA = Assert.IsType<PostIndexViewModel>(viewA.Model);
            Assert.Equal(new long[] { 1 }, modelA.Posts.Select(p => p.Id).ToArray());

            var viewB = Assert.IsType<ViewResult>(await postController.Index(null, "ミカリ", null, null, tagB.TagConceptId));
            var modelB = Assert.IsType<PostIndexViewModel>(viewB.Model);
            Assert.Equal(new long[] { 2 }, modelB.Posts.Select(p => p.Id).ToArray());

            // Post Details marks homograph concept IDs so the UI renders disambiguation notes
            var postDetailView = Assert.IsType<ViewResult>(await postController.Details(1));
            var postDetailModel = Assert.IsType<PostDetailsViewModel>(postDetailView.Model);
            Assert.Contains(tagA.TagConceptId, postDetailModel.HomographConceptIds);

            // Tag Details exposes cross-links to other homograph concepts
            var tagController = CreateTagController(db, tagService, "owner");
            var tagDetailView = Assert.IsType<ViewResult>(await tagController.Details(tagA.TagConceptId, null, null));
            var tagDetailModel = Assert.IsType<TagDetailsViewModel>(tagDetailView.Model);
            Assert.Equal("アニメ作品A", tagDetailModel.DisambiguationHint);
            var otherHomograph = Assert.Single(tagDetailModel.HomographConcepts);
            Assert.Equal(tagB.TagConceptId, otherHomograph.ConceptId);
            Assert.Equal("アニメ作品B", otherHomograph.Hint);

            // Tag Index marks homograph concepts and supports searching by Description
            var tagIndexView = Assert.IsType<ViewResult>(await tagController.Index(q: "アニメ作品B", skip: null));
            var tagIndexModel = Assert.IsType<TagIndexViewModel>(tagIndexView.Model);
            var matchedConcept = Assert.Single(tagIndexModel.Concepts);
            Assert.Equal(tagB.TagConceptId, matchedConcept.Id);
            Assert.Contains(tagB.TagConceptId, tagIndexModel.HomographConceptIds);

            // Tag Disambiguation exposes description and homograph summary
            var disambigView = Assert.IsType<ViewResult>(await tagController.Disambiguation(tagA.TagConceptId));
            var disambigModel = Assert.IsType<DisambiguationViewModel>(disambigView.Model);
            Assert.Equal("アニメ作品A", disambigModel.Description);
            Assert.Single(disambigModel.HomographConcepts);
        }

        [Fact]
        public async Task TagController_CreateHomograph_And_UpdateDescription_EnforcePermissions() {
            await using var db = CreateDatabase();
            var tagService = new TagService(db);

            var tagA = (await tagService.ResolveOrCreateTagsAsync(
                [new TagInputItem { Text = "ミカリ", CreateNewConcept = true, Description = "作品A" }],
                userId: "owner",
                languageCode: "ja")).Single();

            var ownerController = CreateTagController(db, tagService, "owner");
            var createResult = Assert.IsType<RedirectToActionResult>(
                await ownerController.CreateHomograph("ミカリ", "作品B", fromConceptId: tagA.TagConceptId));
            Assert.Equal("Details", createResult.ActionName);

            var newConceptId = Assert.IsType<long>(createResult.RouteValues!["conceptId"]);
            Assert.NotEqual(tagA.TagConceptId, newConceptId);

            // Non-owner cannot edit description
            var strangerController = CreateTagController(db, tagService, "stranger");
            Assert.IsType<ForbidResult>(await strangerController.UpdateDescription(newConceptId, "勝手に変更"));

            // Owner can update description
            await ownerController.UpdateDescription(newConceptId, "アニメ作品Bのミカリ");
            var updatedConcept = await db.TagConcepts.SingleAsync(tc => tc.Id == newConceptId);
            Assert.Equal("アニメ作品Bのミカリ", updatedConcept.Description);
        }

        [Fact]
        public async Task ObjectObjectPlaceholder_IsIgnoredAcrossTagServiceAndControllers() {
            await using var db = CreateDatabase();
            db.Fandoms.Add(new Fandom { Id = 2, Name = "Anime Fandom", ParentFandomId = 1 });
            db.FandomUsers.Add(new FandomUser { FandomId = 2, UserId = "owner" });
            await db.SaveChangesAsync();

            var tagService = new TagService(db);

            // Direct TagService calls ignore "[object Object]" (case-insensitive, including CreateNewConcept)
            var directResolved = await tagService.ResolveOrCreateTagsAsync(
                [
                    new TagInputItem { Text = "[object Object]" },
                    new TagInputItem { Text = " [OBJECT OBJECT] ", CreateNewConcept = true, Description = "broken" },
                    new TagInputItem { Text = "ガブリエル" }
                ],
                userId: "owner",
                languageCode: "ja");

            var validTag = Assert.Single(directResolved);
            Assert.Equal("ガブリエル", validTag.TagText);

            var legacyResolved = await tagService.GetOrCreateTagsAsync(
                ["[object Object]", "ラファエル"],
                userId: "owner",
                languageCode: "ja");
            Assert.Equal("ラファエル", Assert.Single(legacyResolved).TagText);

            // PostController.Create with stale legacy Tags[] ignores "[object Object]" and keeps valid tags
            var postController = CreatePostController(db, tagService, "owner");
            var createResult = Assert.IsType<RedirectToActionResult>(await postController.Create(new PostCreateViewModel {
                FandomId = 2,
                Name = "テスト投稿",
                Text = "本文",
                IsPublic = true,
                Tags = ["[object Object]", "ガブリエル"]
            }));
            Assert.Equal("Details", createResult.ActionName);

            var createdPostId = Assert.IsType<long>(createResult.RouteValues!["id"]);
            var attachedTagTexts = await db.PostTags
                .Where(pt => pt.PostId == createdPostId)
                .Select(pt => pt.Tag!.TagText)
                .ToListAsync();
            Assert.Equal(["ガブリエル"], attachedTagTexts);

            // PostController.AddTag ignores "[object Object]"
            await postController.AddTag(createdPostId, "[object Object]");

            // TagController.CreateHomograph and AddSynonym ignore "[object Object]"
            var tagController = CreateTagController(db, tagService, "owner");
            await tagController.CreateHomograph("[object Object]", "invalid", fromConceptId: validTag.TagConceptId);
            await tagController.AddSynonym(validTag.TagConceptId, "[object Object]");

            Assert.False(await db.Tags.AnyAsync(t => t.NormalizedText == "[object object]"));
        }

        [Fact]
        public async Task PurgeInvalidPlaceholderTagsAsync_DeletesPlaceholderOnlyConcept_AndReassignsWhenMixedWithValidSynonym() {
            await using var db = CreateDatabase();
            var tagService = new TagService(db);

            // 1. Placeholder-only concept (mirrors conceptId=258 "[object Object]" on Post/Details/7)
            var bogusConcept = new TagConcept { Category = "general", UserId = "owner" };
            db.TagConcepts.Add(bogusConcept);
            await db.SaveChangesAsync();

            var bogusTag = new Tag {
                TagConceptId = bogusConcept.Id,
                TagText = "[object Object]",
                NormalizedText = "[object object]",
                LanguageCode = "ja",
                IsCanonical = true
            };
            db.Tags.Add(bogusTag);

            // 2. Valid concept that also has "[object Object]" mixed in as a non-canonical synonym
            var validConcept = new TagConcept { Category = "general", UserId = "owner" };
            db.TagConcepts.Add(validConcept);
            await db.SaveChangesAsync();

            var validCanonicalTag = new Tag {
                TagConceptId = validConcept.Id,
                TagText = "ガブリエル",
                NormalizedText = "ガブリエル",
                LanguageCode = "ja",
                IsCanonical = true
            };
            var mixedInvalidSynonym = new Tag {
                TagConceptId = validConcept.Id,
                TagText = "[object Object]",
                NormalizedText = "[object object]",
                LanguageCode = "ja",
                IsCanonical = false
            };
            db.Tags.AddRange(validCanonicalTag, mixedInvalidSynonym);
            await db.SaveChangesAsync();

            db.TagRelationships.Add(new TagRelationship {
                SubjectConceptId = bogusConcept.Id,
                ObjectConceptId = validConcept.Id,
                Predicate = "related"
            });

            var post = new Post {
                Id = 7,
                UserId = "owner",
                FandomId = 1,
                Subject = "ガブリエル",
                Body = "本文",
                IsPublic = true
            };
            db.Posts.Add(post);
            db.PostTags.AddRange(
                new PostTag { PostId = post.Id, TagConceptId = bogusConcept.Id, TagId = bogusTag.Id, DisplayOrder = 0 },
                new PostTag { PostId = post.Id, TagConceptId = validConcept.Id, TagId = mixedInvalidSynonym.Id, DisplayOrder = 1 });
            await db.SaveChangesAsync();

            var purgedCount = await tagService.PurgeInvalidPlaceholderTagsAsync();
            Assert.Equal(2, purgedCount);

            // Subsequent startup purge is a fast no-op
            Assert.Equal(0, await tagService.PurgeInvalidPlaceholderTagsAsync());

            // Bogus concept, its tag, PostTag, and relationship are completely gone
            Assert.False(await db.TagConcepts.AnyAsync(tc => tc.Id == bogusConcept.Id));
            Assert.False(await db.Tags.AnyAsync(t => t.NormalizedText == "[object object]"));
            Assert.False(await db.TagRelationships.AnyAsync());

            // Valid concept remains intact and PostTag was safely reassigned to validCanonicalTag
            Assert.True(await db.TagConcepts.AnyAsync(tc => tc.Id == validConcept.Id));
            var remainingPostTag = Assert.Single(await db.PostTags.Where(pt => pt.PostId == post.Id).ToListAsync());
            Assert.Equal(validConcept.Id, remainingPostTag.TagConceptId);
            Assert.Equal(validCanonicalTag.Id, remainingPostTag.TagId);
        }

        [Fact]
        public async Task PostRemoveTag_AllowsAuthorOrAdmin_AndForbidsStranger() {
            await using var db = CreateDatabase();
            var tagService = new TagService(db);

            var tags = await tagService.ResolveOrCreateTagsAsync(
                [
                    new TagInputItem { Text = "タグA" },
                    new TagInputItem { Text = "タグB" }
                ],
                userId: "owner",
                languageCode: "ja");

            var post = new Post {
                Id = 20,
                UserId = "owner",
                FandomId = 1,
                Subject = "テスト",
                Body = "本文",
                IsPublic = true
            };
            db.Posts.Add(post);
            db.PostTags.AddRange(
                new PostTag { PostId = post.Id, TagConceptId = tags[0].TagConceptId, TagId = tags[0].Id, DisplayOrder = 0 },
                new PostTag { PostId = post.Id, TagConceptId = tags[1].TagConceptId, TagId = tags[1].Id, DisplayOrder = 1 });
            await db.SaveChangesAsync();

            // Stranger cannot remove tag
            var strangerController = CreatePostController(db, tagService, "stranger");
            Assert.IsType<ForbidResult>(await strangerController.RemoveTag(post.Id, tags[0].TagConceptId));
            Assert.Equal(2, await db.PostTags.CountAsync(pt => pt.PostId == post.Id));

            // Author can remove tag A from post (concept itself remains in dictionary)
            var ownerController = CreatePostController(db, tagService, "owner");
            var ownerResult = Assert.IsType<RedirectToActionResult>(
                await ownerController.RemoveTag(post.Id, tags[0].TagConceptId));
            Assert.Equal("Details", ownerResult.ActionName);
            Assert.Equal([tags[1].TagConceptId], await db.PostTags.Where(pt => pt.PostId == post.Id).Select(pt => pt.TagConceptId).ToListAsync());
            Assert.True(await db.TagConcepts.AnyAsync(tc => tc.Id == tags[0].TagConceptId));

            // Admin can remove tag B even on another user's post
            var adminController = CreatePostController(db, tagService, "stranger", isAdmin: true);
            var adminResult = Assert.IsType<RedirectToActionResult>(
                await adminController.RemoveTag(post.Id, tags[1].TagConceptId));
            Assert.Equal("Details", adminResult.ActionName);
            Assert.Empty(await db.PostTags.Where(pt => pt.PostId == post.Id).ToListAsync());
        }

        [Fact]
        public async Task TagDeleteConcept_EnforcesPermissionsAndOtherUserUsage_AndAllowsCreatorOrAdminDeletion() {
            await using var db = CreateDatabase();
            var tagService = new TagService(db);

            var tags = await tagService.ResolveOrCreateTagsAsync(
                [
                    new TagInputItem { Text = "誤作成タグ" },
                    new TagInputItem { Text = "共有済みタグ" },
                    new TagInputItem { Text = "関連先タグ" }
                ],
                userId: "owner",
                languageCode: "ja");

            var ownUnusedByOthersConceptId = tags[0].TagConceptId;
            var usedByOtherConceptId = tags[1].TagConceptId;
            var relatedConceptId = tags[2].TagConceptId;

            db.TagRelationships.Add(new TagRelationship {
                SubjectConceptId = ownUnusedByOthersConceptId,
                ObjectConceptId = relatedConceptId,
                Predicate = "broader"
            });

            var ownerPost = new Post { Id = 30, UserId = "owner", FandomId = 1, Subject = "自分", Body = "本文", IsPublic = true };
            var otherPost = new Post { Id = 31, UserId = "other-user", FandomId = 1, Subject = "他者", Body = "本文", IsPublic = true };
            db.Posts.AddRange(ownerPost, otherPost);
            db.PostTags.AddRange(
                new PostTag { PostId = ownerPost.Id, TagConceptId = ownUnusedByOthersConceptId, TagId = tags[0].Id },
                new PostTag { PostId = otherPost.Id, TagConceptId = usedByOtherConceptId, TagId = tags[1].Id });
            await db.SaveChangesAsync();

            // Stranger is forbidden
            var strangerController = CreateTagController(db, tagService, "stranger");
            Assert.IsType<ForbidResult>(await strangerController.DeleteConcept(ownUnusedByOthersConceptId));

            // Creator can delete own tag (attached only to creator's own post and a relationship)
            var ownerController = CreateTagController(db, tagService, "owner");
            var deleteOwnResult = Assert.IsType<RedirectToActionResult>(
                await ownerController.DeleteConcept(ownUnusedByOthersConceptId));
            Assert.Equal("Index", deleteOwnResult.ActionName);
            Assert.False(await db.TagConcepts.AnyAsync(tc => tc.Id == ownUnusedByOthersConceptId));
            Assert.False(await db.PostTags.AnyAsync(pt => pt.TagConceptId == ownUnusedByOthersConceptId));
            Assert.False(await db.TagRelationships.AnyAsync(r => r.SubjectConceptId == ownUnusedByOthersConceptId));

            // Creator CANNOT delete a tag that is used on another user's post
            var blockedResult = Assert.IsType<RedirectToActionResult>(
                await ownerController.DeleteConcept(usedByOtherConceptId));
            Assert.Equal("Disambiguation", blockedResult.ActionName);
            Assert.Equal("Tag_DeleteUsedByOthers", ownerController.TempData["DeleteError"]);
            Assert.True(await db.TagConcepts.AnyAsync(tc => tc.Id == usedByOtherConceptId));

            // Admin CAN delete even when used on other users' posts
            var adminController = CreateTagController(db, tagService, "stranger", isAdmin: true);
            var adminDeleteResult = Assert.IsType<RedirectToActionResult>(
                await adminController.DeleteConcept(usedByOtherConceptId));
            Assert.Equal("Index", adminDeleteResult.ActionName);
            Assert.False(await db.TagConcepts.AnyAsync(tc => tc.Id == usedByOtherConceptId));
            Assert.False(await db.PostTags.AnyAsync(pt => pt.TagConceptId == usedByOtherConceptId));
        }

        private static ApplicationDbContext CreateDatabase() {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            db.Users.AddRange(
                new ApplicationUser { Id = "owner", UserName = "owner" },
                new ApplicationUser { Id = "other-user", UserName = "other" },
                new ApplicationUser { Id = "stranger", UserName = "stranger" });
            db.Fandoms.Add(new Fandom { Id = 1, Name = "Anime A Fandom" });
            db.SaveChanges();
            return db;
        }

        private static TagController CreateTagController(ApplicationDbContext db, ITagService tagService, string? userId = null, bool isAdmin = false) {
            var httpContext = CreateHttpContext(userId, isAdmin);
            return new TagController(db, tagService, new StubStringLocalizer<SharedResource>()) {
                ControllerContext = new ControllerContext(new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor())),
                TempData = new TempDataDictionary(httpContext, new InMemoryTempDataProvider())
            };
        }

        private static PostController CreatePostController(ApplicationDbContext db, ITagService tagService, string? userId = null, bool isAdmin = false) {
            var httpContext = CreateHttpContext(userId, isAdmin);
            return new PostController(db, tagService, null!, null!, new MarkdownService(), new StubStringLocalizer<SharedResource>()) {
                ControllerContext = new ControllerContext(new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor())),
                TempData = new TempDataDictionary(httpContext, new InMemoryTempDataProvider())
            };
        }

        private static DefaultHttpContext CreateHttpContext(string? userId, bool isAdmin = false) {
            var context = new DefaultHttpContext();
            if (userId != null) {
                var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
                if (isAdmin) {
                    claims.Add(new Claim(ClaimTypes.Role, "Admin"));
                }
                context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            }
            return context;
        }

        private sealed class StubStringLocalizer<T> : IStringLocalizer<T> {
            public LocalizedString this[string name] => new(name, name);
            public LocalizedString this[string name, params object[] arguments] =>
                new(name, arguments.Length > 0 ? string.Join(" ", arguments) : name);
            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
        }

        private sealed class InMemoryTempDataProvider : ITempDataProvider {
            private readonly Dictionary<string, object> _data = new();
            public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>(_data);
            public void SaveTempData(HttpContext context, IDictionary<string, object> values) {
                _data.Clear();
                foreach (var kvp in values) {
                    _data[kvp.Key] = kvp.Value;
                }
            }
        }
    }
}
