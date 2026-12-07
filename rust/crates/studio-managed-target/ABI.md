# Managed target primitive boundary

`ManagedTarget::dispatch(Value, &mut dyn studio_runtime::Broker)` is the reusable
Rust API. `studio_managed_target_call` / `studio_managed_target_free` expose the
same API as UTF-8 JSON C callbacks (pointer + usize length, cdecl; separate release
callback). Requests and replies use `{ok,value,error:{kind,message}}` envelopes.
The native engine owns selectors, catalogs, signatures, paths, ranges, leases,
hook rules, request queue, cancellation, deduplication, and transport.

Commands: `create {catalogs,hooks}` -> `{context}`; `bind {context,threadId}`;
`execute {context,threadId,lease,request}` -> RuntimeMemberResult; `release`,
`abandon`, `cleanup`, `clearHooks`, `dispose`; `hook {key,instance}`. Server
commands `server.start` -> `{pipeName}`, `server.pump {threadId}`,
`server.status` -> `{finished,error,pending}`, and `server.stop` use the same
context. Catalog operations `catalogs.load {bindingDirectory,gameDirectory,runtime}`
and `catalogs.verify {gameDirectory,catalog}` perform native hash/path validation.

The broker's object references are `null` or `{id:u64,typeId:u64}`. IDs identify
rooted engine objects, never process addresses. Metadata IDs are stable for an
engine context. All operations below execute synchronously on the calling thread.

- `scope.begin`; `scope.end {keep:[objectId]}`: release objects outside the
  native engine's retained set. Metadata IDs remain valid until disposal.
- `check`: current cancellation primitive; `context {request}`: optional
  provider/test context callback. Built-in provider policy is native.
- `type.find {module,name}` -> array of `{id,name}` (exact module stem and type).
- `type.info {type}` -> full metadata described below.
- `type.isInstance {type,object}` -> boolean.
- `field.get` / `property.get {field,target:objectId|null}` -> object reference.
- `field.set` / `property.set {field,target,value:objectId|null}` -> null.
- `method.invoke {method,target,arguments:[objectId|null]}` -> object reference.
  Target invocation failures have error kind `invocation`.
- `object.scalar {object}` -> invariant scalar/string text (enum underlying
  value). `object.createScalar {type,text}` boxes already-validated scalar text.
- `object.createStruct {type,fields:[{field,value:objectId|null}]}` allocates and
  assigns the exact supplied field IDs, without selecting fields or conversions.
- `object.equals` and `object.referenceEquals {left,right}` -> boolean.
- `collection.count {mode,target,property}` -> integer; `collection.get`
  additionally `index`; `collection.set` additionally `index,value`. Mode is
  `array`, `list` (the exact List<T> type was checked natively), or `property`
  using the supplied indexer/count property IDs.
- `hook.register {key,method}`: install exact method postfix, invoking dispatch
  `hook` with the same key and actual instance. `hook.remove {key}`.

Type metadata: `{id,name,isValueType,isEnum,enumType:{id,name},isPrimitive,
isArray,rank,elementType:u64,isByRef,isPointer,isTask,isEnumerator,isDelegate,
genericDefinition,genericArguments:[typeId],baseNames:[name],fields,methods,properties}`.
Referenced type summaries carry `{id,name,isByRef,isPointer,isTask,isEnumerator,
isDelegate}`. Fields are declared-only `{kind:'field',id,name,type:summary,
declaringType:typeId,isStatic,isReadOnly,isLiteral,isThreadStatic,isPublic,token}`.
Methods are declared-only `{id,name,declaringType,isStatic,isGeneric,isAbstract,
hasBody,async,token,returnType:summary,parameters:[{type:summary,isOut}]}`.
Properties include inherited accessors and are `{kind:'property',id,name,type,
isStatic,isReadOnly,indexCount,canRead,canWrite}`. No reflection policy is hidden
inside these inventory operations.

The direct primitive adapter may implement the same interface with CLR reflection
or the IL2CPP C API. A concrete provider owns only the engine-specific mechanism
for invoking `server.pump` on its game thread.
