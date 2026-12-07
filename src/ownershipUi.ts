import * as vscode from 'vscode';
import { elementOpenCommand } from './aot';
import { BridgeResult } from './bridgeContract';
import { XppServerClient } from './serverClient';

export type OwnershipCase =
    | 'SameModel'
    | 'SamePackageOtherCustomModel'
    | 'ReferencedCustomPackage'
    | 'UnreferencedCustomPackage'
    | 'StandardOrSealed';

export interface ClassifyOwnershipResult extends BridgeResult {
    case?: OwnershipCase | string;
    ownershipCase?: OwnershipCase | string;
    ownerModel?: string;
    ownerPackage?: string;
    targetModel?: string;
    targetPackage?: string;
    canExtend?: boolean;
    cannotExtendReason?: string;
    needsPackageReference?: boolean;
    wouldCreateReferenceCycle?: boolean;
    samePackageSealed?: boolean;
    friendPackageNote?: string;
}

export interface CheckOwnershipOptions {
    objectType: string;
    objectName: string;
    modelName?: string;
    extensionKind?: 'metadata' | 'coc' | 'eventHandler' | string;
    /** Label for the override button in the SameModel modal (default: 'Create extension anyway'). */
    sameModelOverrideLabel?: string;
    /** Pre-fetched classify_ownership result to avoid a second bridge round-trip. */
    classified?: ClassifyOwnershipResult;
}

export interface OwnershipDecision {
    proceed: boolean;
    confirmSameModelExtension?: boolean;
    ownershipChoice?: 'extend' | 'editOwner';
    ownershipReason?: string;
    addPackageReference?: string;
}

const CrossCustomCases = new Set([
    'samepackageothercustommodel',
    'referencedcustompackage',
    'unreferencedcustompackage',
]);

/** Opens a base element in its native editor (code view for classes, element designer otherwise). */
export async function openBaseElement(objectType: string, objectName: string): Promise<void> {
    const open = elementOpenCommand(objectType, objectName);
    await vscode.commands.executeCommand(open.command, ...(open.arguments ?? []));
}

/** Extra create_object / update_object fields carrying the user's ownership confirmation. */
export function ownershipWriteFlags(decision: OwnershipDecision): Record<string, unknown> {
    return {
        ...(decision.confirmSameModelExtension ? { confirmSameModelExtension: true } : {}),
        ...(decision.ownershipChoice ? { ownershipChoice: decision.ownershipChoice } : {}),
        ...(decision.ownershipReason ? { ownershipReason: decision.ownershipReason } : {}),
    };
}

/** Calls classify_ownership without prompting (useful when callers adapt their flow by ownership case). */
export async function classifyExtensionOwnership(
    server: XppServerClient,
    options: Omit<CheckOwnershipOptions, 'sameModelOverrideLabel'>,
): Promise<ClassifyOwnershipResult | undefined> {
    const { objectType, objectName, modelName, extensionKind } = options;
    const result = await server.bridge<ClassifyOwnershipResult>('classify_ownership', {
        objectType,
        objectName,
        ...(modelName ? { modelName } : {}),
        intent: 'extend',
        ...(extensionKind ? { extensionKind } : {}),
    }).catch(() => undefined);
    return result && result.success !== false ? result : undefined;
}

/**
 * Classifies ownership of a base element before creating a metadata or code extension in VS Code,
 * showing modal guidance for same-model or cross-custom-model extensions.
 */
export async function confirmExtensionOwnership(
    server: XppServerClient,
    options: CheckOwnershipOptions,
): Promise<OwnershipDecision> {
    const { objectType, objectName, modelName } = options;
    const result = 'classified' in options ? options.classified : await classifyExtensionOwnership(server, options);
    if (!result) {
        return { proceed: true };
    }

    const kind = String(result.case ?? result.ownershipCase ?? '').toLowerCase();
    const ownerModel = result.ownerModel || 'your model';
    const targetModel = result.targetModel || modelName || 'your model';
    const ownerPackage = result.ownerPackage;

    if (kind === 'samemodel') {
        const openLabel = `Open ${objectName}`;
        const anywayLabel = options.sameModelOverrideLabel ?? 'Create extension anyway';
        const choice = await vscode.window.showWarningMessage(
            `${objectName} is in your model ${ownerModel}. Modify it directly instead of creating an extension in the same model.`,
            { modal: true },
            openLabel,
            anywayLabel,
        );
        if (choice === openLabel) {
            await openBaseElement(objectType, objectName);
            return { proceed: false };
        }
        if (choice === anywayLabel) {
            return { proceed: true, confirmSameModelExtension: true };
        }
        return { proceed: false };
    }

    if (CrossCustomCases.has(kind)) {
        const openInOwnerLabel = `Open ${objectName} (in ${ownerModel})`;
        const canExtend = result.canExtend !== false && !result.wouldCreateReferenceCycle && !result.samePackageSealed;
        if (!canExtend) {
            const reason = result.cannotExtendReason || result.message
                || `${objectName} (in ${ownerModel}) cannot be extended from ${targetModel}.`;
            const text = [reason, result.friendPackageNote].filter(Boolean).join('\n\n');
            const choice = await vscode.window.showWarningMessage(text, { modal: true }, openInOwnerLabel);
            if (choice === openInOwnerLabel) {
                await openBaseElement(objectType, objectName);
            }
            return { proceed: false };
        }

        const needsRef = !!result.needsPackageReference;
        const extendLabel = needsRef
            ? `Extend in ${targetModel} (add ${ownerPackage ? `${ownerPackage} ` : 'package '}reference)`
            : `Extend in ${targetModel}`;
        const promptText = [
            result.message || `${objectName} belongs to custom model ${ownerModel}${ownerPackage ? ` (package ${ownerPackage})` : ''}.`,
            result.friendPackageNote,
        ].filter(Boolean).join('\n\n');
        const choice = await vscode.window.showWarningMessage(promptText, { modal: true }, extendLabel, openInOwnerLabel);
        if (choice === extendLabel) {
            return {
                proceed: true,
                ownershipChoice: 'extend',
                ownershipReason: 'Chosen in VS Code prompt',
                addPackageReference: needsRef ? ownerPackage : undefined,
            };
        }
        if (choice === openInOwnerLabel) {
            await openBaseElement(objectType, objectName);
        }
        return { proceed: false };
    }

    return { proceed: true };
}

/**
 * Checks ownership before copying a non-delegate event handler snippet to the clipboard.
 * Warns on same-model or non-extensible custom elements without mutating model descriptors.
 */
export async function confirmEventHandlerCopy(
    server: XppServerClient,
    objectType: string,
    objectName: string,
    modelName?: string,
): Promise<boolean> {
    const result = await classifyExtensionOwnership(server, {
        objectType,
        objectName,
        modelName,
        extensionKind: 'eventHandler',
    });
    if (!result) {
        return true;
    }

    const kind = String(result.case ?? result.ownershipCase ?? '').toLowerCase();
    const ownerModel = result.ownerModel || 'your model';
    const targetModel = result.targetModel || modelName || 'your model';

    if (kind === 'samemodel') {
        const openLabel = `Open ${objectName}`;
        const anywayLabel = 'Copy event handler anyway';
        const choice = await vscode.window.showWarningMessage(
            `${objectName} is in your model ${ownerModel}. Modify it directly instead of creating an extension in the same model.`,
            { modal: true },
            openLabel,
            anywayLabel,
        );
        if (choice === openLabel) {
            await openBaseElement(objectType, objectName);
            return false;
        }
        return choice === anywayLabel;
    }

    if (CrossCustomCases.has(kind)) {
        const openInOwnerLabel = `Open ${objectName} (in ${ownerModel})`;
        const canExtend = result.canExtend !== false && !result.wouldCreateReferenceCycle && !result.samePackageSealed;
        if (!canExtend) {
            const reason = result.cannotExtendReason || result.message
                || `${objectName} (in ${ownerModel}) cannot be handled from ${targetModel}.`;
            const text = [reason, result.friendPackageNote].filter(Boolean).join('\n\n');
            const choice = await vscode.window.showWarningMessage(text, { modal: true }, openInOwnerLabel);
            if (choice === openInOwnerLabel) {
                await openBaseElement(objectType, objectName);
            }
            return false;
        }

        const copyLabel = 'Copy event handler';
        const promptText = [
            result.message || `${objectName} belongs to custom model ${ownerModel}.`,
            result.friendPackageNote,
        ].filter(Boolean).join('\n\n');
        const choice = await vscode.window.showWarningMessage(promptText, { modal: true }, copyLabel, openInOwnerLabel);
        if (choice === openInOwnerLabel) {
            await openBaseElement(objectType, objectName);
            return false;
        }
        return choice === copyLabel;
    }

    return true;
}

/** Ensures targetModel's descriptor references ownerPackage before creating a cross-package extension. */
export async function ensurePackageReference(
    server: XppServerClient,
    targetModel: string,
    ownerPackage: string,
): Promise<void> {
    const model = await server.bridge('get_model', { name: targetModel });
    if (!model.success) {
        throw new Error(model.message ?? `Could not read model ${targetModel}.`);
    }
    const existing: string[] = Array.isArray(model.references) ? model.references : [];
    if (existing.some(r => r.toLowerCase() === ownerPackage.toLowerCase())) {
        return;
    }
    const updated = await server.bridge('update_model', {
        name: targetModel,
        displayName: model.displayName,
        description: model.description,
        references: [...existing, ownerPackage],
        ...(Array.isArray(model.internalsVisibleTo) ? { internalsVisibleTo: model.internalsVisibleTo } : {}),
    });
    if (!updated.success) {
        throw new Error(updated.message ?? `Could not add package reference ${ownerPackage} to ${targetModel}.`);
    }
}
