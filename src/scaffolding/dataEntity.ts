import { SourceField } from './report';
import { ElementSpec } from './xpp';

export interface DataEntityInput {
    /** Entity name, e.g. ABCVehicleGroupEntity; the staging table is ABCVehicleGroupStaging. */
    entity: string;
    /** The table the entity reads and writes. */
    table: string;
    label: string;
    /** OData names: singular entity and plural collection. */
    publicName: string;
    collectionName: string;
    /** Fields of the table the entity exposes. */
    fields: SourceField[];
    /** The table's natural key fields (the entity key). */
    keyFields: string[];
    /** The table saves data per company (the entity then has a company context). */
    perCompany: boolean;
}

const StagingFieldTypes: Record<string, string> = {
    String: 'String', Int: 'Int', Integer: 'Int', Real: 'Real', Date: 'Date', UtcDateTime: 'UtcDateTime', DateTime: 'UtcDateTime',
    Enum: 'Enum', Guid: 'Guid', Time: 'Time',
};

/** Fields an entity can stage: RecId references (Int64) and containers are not staged. */
export const entityFieldSupported = (f: SourceField) => !!StagingFieldTypes[f.type];

/** The staging table's name as in standard D365FO: the entity name without "Entity", plus "Staging". */
export const stagingTableName = (entity: string) => `${entity.replace(/(?<=.)Entity$/, '')}Staging`;

/**
 * A data entity over one table, enabled for OData and data management, as Visual Studio's data entity wizard creates it:
 * entity fields named like the table fields and the natural key as entity key. F&O Studio's server generates the staging
 * table with the entity (DataManagementStagingTable names a table that does not exist yet): the data management fields
 * (DefinitionGroup, ExecutionId, IsSelected, TransferStatus), the same fields, StagingIdx and relation DataEntity.
 */
export function dataEntityElements(input: DataEntityInput): ElementSpec[] {
    const { entity, table, label, publicName, collectionName, fields, keyFields, perCompany } = input;
    const staging = stagingTableName(entity);
    return [
        {
            objectType: 'AxDataEntityView', objectName: entity, body: {
                typedMetadata: {
                    Label: label, PublicEntityName: publicName, PublicCollectionName: collectionName, IsPublic: 'Yes',
                    DataManagementEnabled: 'Yes', DataManagementStagingTable: staging, EntityCategory: 'Reference',
                    PrimaryKey: 'EntityKey', ...(perCompany ? { PrimaryCompanyContext: 'DataAreaId' } : {}),
                    ViewMetadata: { Name: entity, DataSources: [{ $type: 'AxQuerySimpleRootDataSource', Name: table, Table: table, DynamicFields: 'Yes' }] },
                    Fields: fields.map(f => ({ $type: 'AxDataEntityViewMappedField', Name: f.name, DataSource: table, DataField: f.name })),
                    Keys: [{ Name: 'EntityKey', Fields: keyFields.map(k => ({ DataField: k })) }],
                },
            },
        },
        { objectType: 'AxSecurityPrivilege', objectName: `${entity}View`, body: { properties: { Label: label }, dataEntityPermissions: [{ name: entity, grant: 'Read' }] } },
        {
            objectType: 'AxSecurityPrivilege', objectName: `${entity}Maintain`,
            body: { properties: { Label: label }, dataEntityPermissions: [{ name: entity, grant: 'Read,Update,Create,Correct,Delete' }] },
        },
    ];
}
