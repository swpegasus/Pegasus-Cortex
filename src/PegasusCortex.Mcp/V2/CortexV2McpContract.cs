using System.Text.Json;
using System.Text.Json.Nodes;
using Pegasus.Cortex.Contracts.V2;

namespace Pegasus.Cortex.Mcp.V2;

public static class CortexV2McpContract
{
    public static readonly IReadOnlyList<string> ToolNames = Array.AsReadOnly(
    [
        "cortex_status",
        "cortex_namespaces",
        "cortex_start",
        "cortex_search",
        "cortex_read",
        "cortex_task",
        "cortex_knowledge",
        "cortex_finish"
    ]);

    public static JsonArray ListTools() =>
    [
        Tool("cortex_status", "Status; optional profile availability.", EmptySchema(), readOnly: true),
        Tool("cortex_namespaces", "List namespaces.", NamespacesSchema(), readOnly: true),
        Tool("cortex_start", "Task brief; detailed adds metadata. Unavailable personal profile omits knowledge.user; inspect effectiveNamespaces.", StartSchema(), readOnly: true),
        Tool("cortex_search", "Search explicit namespaces; compose knowledge before exact read. Unavailable profile omits knowledge.user; restart stale personal cursors.", SearchSchema(), readOnly: true),
        Tool("cortex_read", "Read 1-8 exact full records.", ReadSchema(), readOnly: true),
        Tool("cortex_task", "Manage tasks and retain safe owner evidence.", TaskSchema(), readOnly: false),
        Tool("cortex_knowledge", "Manage knowledge.", KnowledgeSchema(), readOnly: false),
        Tool("cortex_finish", "Commit finish.", FinishSchema(), readOnly: false)
    ];

    private static JsonObject Tool(
        string name,
        string description,
        JsonObject schema,
        bool readOnly) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = schema,
        ["annotations"] = new JsonObject
        {
            ["readOnlyHint"] = readOnly,
            ["destructiveHint"] = false,
            ["idempotentHint"] = true,
            ["openWorldHint"] = false
        }
    };

    private static JsonObject EmptySchema() => ObjectSchema(new JsonObject(), []);

    private static JsonObject NamespacesSchema() => ObjectSchema(new JsonObject
    {
        ["afterNamespace"] = Identifier(),
        ["limit"] = Integer(1, CortexV2Limits.MaximumPageSize, CortexV2Limits.DefaultPageSize),
        ["maxUtf8Bytes"] = CompactBudget()
    }, []);

    private static JsonObject StartSchema() => ObjectSchema(new JsonObject
    {
        ["namespaces"] = NamespaceArray(),
        ["intent"] = String(CortexV2Limits.MaximumIntentCharacters),
        ["taskId"] = Identifier(),
        ["phaseId"] = Identifier(),
        ["knownContextCursor"] = String(CortexV2Limits.MaximumContextCursorCharacters),
        ["maxUtf8Bytes"] = StartBudget(),
        ["format"] = PreviewFormat()
    }, ["namespaces", "intent"]);

    private static JsonObject SearchSchema() => ObjectSchema(new JsonObject
    {
        ["namespaces"] = NamespaceArray(),
        ["text"] = String(CortexV2Limits.MaximumContentCharacters),
        ["kinds"] = EnumArray<CortexKnowledgeKindV2>(8),
        ["afterCursor"] = String(CortexV2Limits.MaximumContextCursorCharacters),
        ["limit"] = Integer(1, CortexV2Limits.MaximumPageSize, CortexV2Limits.DefaultPageSize),
        ["maxUtf8Bytes"] = CompactBudget(),
        ["format"] = PreviewFormat()
    }, ["namespaces", "text"]);

    private static JsonObject ReadSchema()
    {
        var schema = ObjectSchema(new JsonObject
        {
            ["namespace"] = Namespace(),
            ["recordType"] = Enum<CortexRecordTypeV2>(),
            ["recordId"] = Identifier(),
            ["revision"] = Integer(1, long.MaxValue),
            ["records"] = new JsonObject
            {
                ["type"] = "array",
                ["minItems"] = 1,
                ["maxItems"] = CortexV2Limits.MaximumBatchReadRecords,
                ["uniqueItems"] = true,
                ["items"] = RecordCoordinateSchema()
            },
            ["maxUtf8Bytes"] = ExactBudget()
        }, []);
        schema["oneOf"] = new JsonArray(
            new JsonObject
            {
                ["required"] = new JsonArray("namespace", "recordType", "recordId")
            },
            new JsonObject
            {
                ["required"] = new JsonArray("records")
            });
        return schema;
    }

    private static JsonObject RecordCoordinateSchema() => ObjectSchema(new JsonObject
    {
        ["namespace"] = Namespace(),
        ["recordType"] = Enum<CortexRecordTypeV2>(),
        ["recordId"] = Identifier(),
        ["revision"] = Integer(1, long.MaxValue)
    }, ["namespace", "recordType", "recordId"]);

    private static JsonObject TaskSchema() => ObjectSchema(new JsonObject
    {
        ["namespace"] = Namespace(),
        ["action"] = Enum<CortexTaskActionV2>(),
        ["taskId"] = Identifier(),
        ["expectedRevision"] = Integer(1, long.MaxValue),
        ["idempotencyKey"] = Identifier(),
        ["title"] = String(CortexV2Limits.MaximumTitleCharacters),
        ["content"] = String(CortexV2Limits.MaximumContentCharacters, 0),
        ["assignee"] = DeclaredParticipant(),
        ["claimedBy"] = DeclaredParticipant(),
        ["reason"] = String(CortexV2Limits.MaximumReasonCharacters),
        ["dependencyId"] = Identifier(),
        ["dependencies"] = IdentifierArray(CortexV2Limits.MaximumDependencies),
        ["firstRevision"] = Integer(1, long.MaxValue),
        ["lastRevision"] = Integer(1, long.MaxValue),
        ["afterTaskId"] = Identifier(),
        ["limit"] = Integer(1, CortexV2Limits.MaximumPageSize, CortexV2Limits.DefaultPageSize),
        ["maxUtf8Bytes"] = CompactBudget(),
        ["phaseId"] = Identifier(),
        ["checkpointSubject"] = String(CortexV2Limits.MaximumCheckpointSubjectCharacters),
        ["workflow"] = TaskWorkflowDefinitionSchema(),
        ["participantTaskId"] = DeclaredTaskParticipant(),
        ["attemptId"] = Identifier(),
        ["submission"] = TaskSubmissionSchema(),
        ["review"] = TaskReviewSchema(),
        ["beforeTaskId"] = Identifier(),
        ["afterSiblingTaskId"] = Identifier(),
        ["selection"] = TaskSelectionSchema(),
        ["checkpoint"] = ObjectSchema(new JsonObject
        {
            ["kind"] = Enum<CortexProgressCheckpointKindV2>(),
            ["label"] = String(CortexProgressLimitsV2.MaximumLabelCharacters),
            ["note"] = String(CortexProgressLimitsV2.MaximumNoteCharacters, 0)
        }, ["kind", "label"]),
        ["baseline"] = ObjectSchema(new JsonObject
        {
            ["namespace"] = Namespace(),
            ["recordType"] = new JsonObject { ["type"] = "string", ["const"] = "knowledge" },
            ["recordId"] = Identifier(),
            ["revision"] = Integer(1, long.MaxValue)
        }, ["namespace", "recordType", "recordId", "revision"]),
        ["snapshotCursor"] = String(CortexProgressLimitsV2.MaximumSnapshotCursorCharacters),
        ["evidenceId"] = Identifier(),
        ["jobEvidenceSelector"] = TaskJobEvidenceSelectorSchema()
    }, ["namespace", "action"]);

    private static JsonObject TaskJobEvidenceSelectorSchema()
    {
        JsonObject OwnerId()
        {
            var value = String(CortexRetainedJobEvidenceLimitsV2.MaximumSelectorIdentifierCharacters);
            value["pattern"] = "^[A-Za-z0-9._:-]+$";
            return value;
        }
        var sequence = String(CortexRetainedJobEvidenceLimitsV2.MaximumSequenceCharacters);
        sequence["pattern"] = "^[1-9][0-9]{0,18}$";
        sequence["description"] = "Positive ASCII Int64 text; max 9223372036854775807.";
        var incarnation = String(32, 32);
        incarnation["pattern"] = "^(?!0{32}$)[0-9a-f]{32}$";
        return ObjectSchema(new JsonObject
        {
            ["jid"] = OwnerId(), ["expectedRid"] = OwnerId(),
            ["expectedSequence"] = sequence, ["expectedSourceIncarnation"] = incarnation
        }, ["jid"]);
    }

    private static JsonObject TaskSelectionSchema()
    {
        var schema = ObjectSchema(new JsonObject
        {
            ["projectId"] = Identifier(),
            ["plan"] = WorkflowTaskCoordinateSchema(),
            ["parentTaskId"] = Identifier()
        }, ["projectId", "plan"]);
        schema["description"] = "Exact plan; claimNext atomic, optional subtree; omit taskId/expectedRevision. Capture/progress: no subtree. No dispatch authority.";
        return schema;
    }

    private static JsonObject TaskWorkflowDefinitionSchema()
    {
        var schema = ObjectSchema(new JsonObject
        {
            ["projectId"] = Identifier(),
            ["planTaskId"] = Identifier(),
            ["coordinatorTaskId"] = DeclaredTaskParticipant(),
            ["kind"] = Enum<CortexTaskWorkflowKindV2>(),
            ["acceptanceCriteria"] = String(CortexTaskWorkflowLimitsV2.MaximumAcceptanceCriteriaCharacters),
            ["parentTaskId"] = Identifier(),
            ["order"] = Integer(long.MinValue, long.MaxValue),
            ["required"] = new JsonObject { ["type"] = "boolean", ["default"] = true }
        }, ["projectId", "planTaskId", "coordinatorTaskId", "kind", "acceptanceCriteria"]);
        schema["description"] = "Stable IDs/order are not dependencies; declarations grant no authority.";
        return schema;
    }

    private static JsonObject WorkflowTaskCoordinateSchema() => ObjectSchema(new JsonObject
    {
        ["namespace"] = Namespace(),
        ["recordType"] = new JsonObject { ["type"] = "string", ["const"] = "task" },
        ["recordId"] = Identifier(),
        ["revision"] = Integer(1, long.MaxValue)
    }, ["namespace", "recordType", "recordId", "revision"]);

    private static JsonObject TaskSubmissionSchema() => ObjectSchema(new JsonObject
    {
        ["fullTask"] = WorkflowTaskCoordinateSchema(),
        ["attemptId"] = Identifier(),
        ["summary"] = String(CortexV2Limits.MaximumEvidenceCharacters),
        ["evidence"] = new JsonObject
        {
            ["type"] = "array",
            ["minItems"] = 1,
            ["maxItems"] = CortexTaskWorkflowLimitsV2.MaximumEvidence,
            ["items"] = TaskEvidenceSchema()
        }
    }, ["fullTask", "attemptId", "summary", "evidence"]);

    private static JsonObject TaskEvidenceSchema()
    {
        var availability = Enum<CortexTaskEvidenceAvailabilityV2>();
        availability["description"] = "Declared availability; not copy, receipt, outcome or effect verification.";
        return ObjectSchema(new JsonObject
        {
            ["evidenceId"] = Identifier(),
            ["task"] = WorkflowTaskCoordinateSchema(),
            ["attemptId"] = Identifier(),
            ["source"] = Identifier(),
            ["summary"] = String(CortexTaskWorkflowLimitsV2.MaximumEvidenceSummaryCharacters),
            ["availability"] = availability,
            ["receiptId"] = Identifier(),
            ["jobId"] = Identifier(),
            ["location"] = String(CortexTaskWorkflowLimitsV2.MaximumEvidenceLocationCharacters),
            ["sha256"] = new JsonObject
            {
                ["type"] = "string",
                ["minLength"] = 64,
                ["maxLength"] = 64,
                ["pattern"] = "^[a-fA-F0-9]{64}$"
            },
            ["pinned"] = new JsonObject { ["type"] = "boolean", ["default"] = false,
                ["description"] = "Cortex relevance, not PAO retention." },
            ["retainedCopy"] = RetainedCopyCoordinateSchema()
        }, ["evidenceId", "task", "attemptId", "source", "summary", "availability"]);
    }

    private static JsonObject RetainedCopyCoordinateSchema()
    {
        var value = WorkflowTaskCoordinateSchema();
        value["properties"]!["recordType"]!["const"] = "knowledge";
        value["properties"]!["revision"] = new JsonObject { ["type"] = "integer", ["const"] = 1 };
        value["description"] = "Copy fidelity; sha256=projection digest.";
        return value;
    }

    private static JsonObject TaskReviewSchema() => ObjectSchema(new JsonObject
    {
        ["submission"] = WorkflowTaskCoordinateSchema(),
        ["attemptId"] = Identifier(),
        ["note"] = String(CortexV2Limits.MaximumReasonCharacters),
        ["verifiedEvidenceIds"] = IdentifierArray(CortexTaskWorkflowLimitsV2.MaximumEvidence)
    }, ["submission", "attemptId", "note"]);

    private static JsonObject DeclaredTaskParticipant()
    {
        var value = Identifier();
        value["description"] = "Declared task; no identity, dispatch or execution authority.";
        return value;
    }

    private static JsonObject KnowledgeSchema() => ObjectSchema(new JsonObject
    {
        ["namespace"] = Namespace(),
        ["action"] = Enum<CortexKnowledgeActionV2>(),
        ["recordId"] = Identifier(),
        ["expectedRevision"] = Integer(1, long.MaxValue),
        ["idempotencyKey"] = Identifier(),
        ["kind"] = Enum<CortexKnowledgeKindV2>(),
        ["tier"] = Enum<CortexKnowledgeTierV2>(),
        ["title"] = String(CortexV2Limits.MaximumTitleCharacters),
        ["content"] = String(CortexV2Limits.MaximumContentCharacters, 0),
        ["tags"] = IdentifierArray(CortexV2Limits.MaximumTags),
        ["provenance"] = ProvenanceSchema(),
        ["replacementRecordId"] = Identifier(),
        ["afterRecordId"] = Identifier(),
        ["limit"] = Integer(1, CortexV2Limits.MaximumConsolidationHeads, CortexV2Limits.DefaultPageSize),
        ["maxUtf8Bytes"] = CompactBudget()
    }, ["namespace", "action"]);

    private static JsonObject FinishSchema() => ObjectSchema(new JsonObject
    {
        ["namespace"] = Namespace(),
        ["taskId"] = Identifier(),
        ["expectedRevision"] = Integer(1, long.MaxValue),
        ["taskAction"] = Enum<CortexFinishTaskActionV2>(),
        ["taskTitle"] = String(CortexV2Limits.MaximumTitleCharacters),
        ["taskContent"] = String(CortexV2Limits.MaximumContentCharacters, 0),
        ["blockedReason"] = String(CortexV2Limits.MaximumReasonCharacters),
        ["checkpoint"] = String(CortexV2Limits.MaximumCheckpointCharacters),
        ["evidence"] = String(CortexV2Limits.MaximumEvidenceCharacters),
        ["handoff"] = String(CortexV2Limits.MaximumHandoffCharacters),
        ["knowledge"] = new JsonObject
        {
            ["type"] = "array",
            ["maxItems"] = CortexV2Limits.MaximumKnowledgeWritesPerFinish,
            ["items"] = FinishKnowledgeSchema()
        },
        ["idempotencyKey"] = Identifier(),
        ["maxUtf8Bytes"] = CompactBudget(CortexV2Limits.MaximumCompactResponseUtf8Bytes),
        ["phaseId"] = Identifier(),
        ["checkpointSubject"] = String(CortexV2Limits.MaximumCheckpointSubjectCharacters)
    },
    [
        "namespace", "taskId", "expectedRevision", "taskAction",
        "checkpoint", "evidence", "knowledge", "idempotencyKey"
    ]);

    private static JsonObject FinishKnowledgeSchema() => ObjectSchema(new JsonObject
    {
        ["recordId"] = Identifier(),
        ["expectedRevision"] = Integer(1, long.MaxValue),
        ["kind"] = Enum<CortexKnowledgeKindV2>(),
        ["tier"] = Enum<CortexKnowledgeTierV2>(),
        ["title"] = String(CortexV2Limits.MaximumTitleCharacters),
        ["content"] = String(CortexV2Limits.MaximumContentCharacters, 0),
        ["tags"] = IdentifierArray(CortexV2Limits.MaximumTags),
        ["provenance"] = ProvenanceSchema(),
        ["idempotencyKey"] = Identifier()
    }, ["recordId", "kind", "tier", "title", "content", "tags", "provenance", "idempotencyKey"]);

    private static JsonObject ProvenanceSchema() => ObjectSchema(new JsonObject
    {
        ["source"] = DeclaredSource(),
        ["sourceId"] = DeclaredParticipant(),
        ["evidence"] = String(CortexV2Limits.MaximumEvidenceCharacters)
    }, ["source"]);

    private static JsonObject DeclaredParticipant()
    {
        var value = Identifier();
        value["description"] = "Declared label; not host identity.";
        return value;
    }

    private static JsonObject DeclaredSource()
    {
        var value = Enum<CortexProvenanceSourceV2>();
        value["description"] = "Declared category; host distinct.";
        return value;
    }

    private static JsonObject ObjectSchema(JsonObject properties, IEnumerable<string> required) => new()
    {
        ["type"] = "object",
        ["properties"] = properties,
        ["required"] = new JsonArray(required.Select(value => JsonValue.Create(value)).ToArray()),
        ["additionalProperties"] = false
    };

    private static JsonObject String(int maximum, int minimum = 1) => new()
    {
        ["type"] = "string",
        ["minLength"] = minimum,
        ["maxLength"] = maximum
    };

    private static JsonObject Identifier() => String(CortexV2Limits.MaximumIdentifierCharacters);

    private static JsonObject Namespace() => String(CortexV2Limits.MaximumNamespaceCharacters);

    private static JsonObject IdentifierArray(int maximum) => new()
    {
        ["type"] = "array",
        ["maxItems"] = maximum,
        ["uniqueItems"] = true,
        ["items"] = Identifier()
    };

    private static JsonObject NamespaceArray() => new()
    {
        ["type"] = "array",
        ["minItems"] = 1,
        ["maxItems"] = CortexV2Limits.MaximumNamespaces,
        ["uniqueItems"] = true,
        ["items"] = Namespace()
    };

    private static JsonObject Integer(long minimum, long maximum, int? defaultValue = null)
    {
        var value = new JsonObject
        {
            ["type"] = "integer",
            ["minimum"] = minimum,
            ["maximum"] = maximum
        };
        if (defaultValue is not null)
            value["default"] = defaultValue.Value;
        return value;
    }

    private static JsonObject CompactBudget(
        int defaultValue = CortexV2Limits.DefaultResponseUtf8Bytes) =>
        Integer(
            CortexV2Limits.MinimumResponseUtf8Bytes,
            CortexV2Limits.MaximumCompactResponseUtf8Bytes,
            defaultValue);

    private static JsonObject StartBudget() =>
        Integer(
            CortexV2Limits.MinimumResponseUtf8Bytes,
            CortexV2Limits.MaximumStartResponseUtf8Bytes,
            CortexV2Limits.DefaultStartResponseUtf8Bytes);

    private static JsonObject ExactBudget() =>
        Integer(
            CortexV2Limits.MinimumResponseUtf8Bytes,
            CortexV2Limits.MaximumResponseUtf8Bytes,
            CortexV2Limits.MaximumResponseUtf8Bytes);

    private static JsonObject PreviewFormat()
    {
        var value = Enum<CortexResponseFormatV2>();
        value["default"] = "compact";
        return value;
    }

    private static JsonObject Enum<T>() where T : struct, Enum => new()
    {
        ["type"] = "string",
        ["enum"] = new JsonArray(
            System.Enum.GetNames<T>()
                .Select(name => JsonValue.Create(JsonNamingPolicy.CamelCase.ConvertName(name)))
                .ToArray())
    };

    private static JsonObject EnumArray<T>(int maximum) where T : struct, Enum => new()
    {
        ["type"] = "array",
        ["maxItems"] = maximum,
        ["uniqueItems"] = true,
        ["items"] = Enum<T>()
    };
}
